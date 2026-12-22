using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EntClinic.Client;
using EntClinic.Protocol;

namespace EntClinic.Client.F5;

/// <summary>
/// Cầu nối giữa 3 màn hình F5 (P2/P3/P4) và NetClient dùng chung của nhóm.
/// - Mọi tác vụ PING, REGISTER_PATIENT, UploadFileAsync (D6 >= 2MB + SHA-256) và ServerEvent đều chạy THẬT trên NetClient.
/// - Khi EntClinic.Server chưa cài xong 4 action hàng chờ (GET_QUEUE_SNAPSHOT, COMPLETE_ROOM, DISPENSE_MEDICINE, GET_SUMMARY),
///   Gateway hiển thị rõ chế độ "MẪU CỤC BỘ 20 BN" (đồng bộ tức thời giữa P2/P3/P4) và tự chuyển LIVE khi Server hỗ trợ.
/// </summary>
public sealed class F5ClinicGateway : IAsyncDisposable
{
    private readonly NetClient _net;
    private readonly string _roomName;
    private bool _loggedFallbackOnce;
    private int _disposed;

    public string RoomName => _roomName;
    public string ClientId => _net.ClientId;
    public bool IsConnected => _net.IsConnected;
    public bool IsUsingServerQueue { get; private set; }

    public event Action<bool, string>? ConnectionStateChanged;
    public event Action<bool>? QueueModeChanged; // true = LIVE SERVER, false = MAU CUC BO
    public event Action<F5QueueSnapshot>? DataUpdated;
    public event Action<string>? LogReceived;

    public F5ClinicGateway(string roomName, string clientId)
    {
        _roomName = roomName;
        _net = new NetClient(clientId);
        _net.ConnectionStateChanged += OnNetConnectionStateChanged;
        _net.EventReceived += OnNetEventReceived;
        LocalDemoStore.Instance.Changed += OnLocalStoreChanged;
    }

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        Log($"Đang kết nối TCP Server {host}:{port} với ClientId='{_net.ClientId}'...");
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            await _net.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            // RefreshOrFallbackAsync đã được gọi từ OnNetConnectionStateChanged qua Task.Run
        }
        catch (Exception ex)
        {
            Log($"Không kết nối được Server thật ({ex.Message}). Tạm nạp bộ 20 BN mẫu cục bộ để kiểm thử giao diện.");
            SwitchToLocalDemo();
        }
    }

    public Task DisconnectAsync() => _net.DisconnectAsync();

    public async Task<(bool Ok, long ElapsedMs, string Message)> SendPingAsync(CancellationToken ct = default)
    {
        if (!_net.IsConnected)
            return (false, 0, "Chưa kết nối tới Server.");

        var sw = Stopwatch.StartNew();
        try
        {
            CommandResponse resp = await SendCommandWithTimeoutAsync(ProtocolActions.Ping, null, null, 5, ct)
                .ConfigureAwait(false);
            sw.Stop();
            return resp.Ok
                ? (true, sw.ElapsedMilliseconds, $"PONG {sw.ElapsedMilliseconds} ms")
                : (false, sw.ElapsedMilliseconds, FormatError(resp.ErrorCode, resp.ErrorMessage));
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public async Task<F5OpResult<RegisterPatientResult>> RegisterTestPatientOnServerAsync(
        string patientCode, string fullName, bool hasAppointment, string? pendingOrderRoom, CancellationToken ct = default)
    {
        if (!_net.IsConnected)
            return new F5OpResult<RegisterPatientResult>(false, "NOT_CONNECTED", "Chưa kết nối tới EntClinic.Server.");

        string reqId = Guid.NewGuid().ToString("N");
        var payload = new RegisterPatientPayload(patientCode, fullName, hasAppointment, pendingOrderRoom);
        try
        {
            CommandResponse resp = await SendCommandWithTimeoutAsync(ProtocolActions.RegisterPatient, payload, reqId, 10, ct)
                .ConfigureAwait(false);
            if (!resp.Ok || resp.Data is null)
                return new F5OpResult<RegisterPatientResult>(false, resp.ErrorCode, FormatError(resp.ErrorCode, resp.ErrorMessage));

            RegisterPatientResult? result = resp.Data.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions);
            return result is null
                ? new F5OpResult<RegisterPatientResult>(false, ProtocolErrorCodes.BadRequest, "Phản hồi REGISTER_PATIENT không hợp lệ.")
                : new F5OpResult<RegisterPatientResult>(true, null,
                    $"Đã tạo Visit thật trên Server: {result.VisitId} (STT #{result.QueueNumber})", result, resp.IsDuplicate);
        }
        catch (Exception ex)
        {
            return new F5OpResult<RegisterPatientResult>(false, "NETWORK_ERROR", ex.Message);
        }
    }

    public async Task RefreshOrFallbackAsync(CancellationToken ct = default)
    {
        if (!_net.IsConnected)
        {
            SwitchToLocalDemo();
            return;
        }

        try
        {
            CommandResponse resp = await SendCommandWithTimeoutAsync(F5Actions.GetQueueSnapshot, null, null, 8, ct)
                .ConfigureAwait(false);

            if (resp.Ok && resp.Data is not null)
            {
                F5QueueSnapshot? snap = TryParseServerSnapshot(resp.Data.Value);
                if (snap is not null)
                {
                    bool modeChanged = !IsUsingServerQueue;
                    IsUsingServerQueue = true;
                    _loggedFallbackOnce = false;
                    if (modeChanged) QueueModeChanged?.Invoke(true);
                    DataUpdated?.Invoke(snap);
                    return;
                }
            }

            if (string.Equals(resp.ErrorCode, ProtocolErrorCodes.UnknownAction, StringComparison.OrdinalIgnoreCase))
            {
                if (!_loggedFallbackOnce)
                {
                    _loggedFallbackOnce = true;
                    Log("Server hiện chưa có action GET_QUEUE_SNAPSHOT (chờ F2/F3). Hàng chờ hiển thị bộ 20 BN mẫu cục bộ; upload file D6 / PING / REGISTER_PATIENT vẫn đi qua NetClient thật!");
                }
                SwitchToLocalDemo();
                return;
            }

            Log($"Cảnh báo đồng bộ snapshot: {FormatError(resp.ErrorCode, resp.ErrorMessage)}");
        }
        catch (Exception ex)
        {
            Log($"Lỗi tải snapshot từ Server: {ex.Message}");
            if (!IsUsingServerQueue) SwitchToLocalDemo();
        }
    }

    public async Task<F5OpResult<F5PatientItem>> CallNextAsync(CancellationToken ct = default)
    {
        if (!IsUsingServerQueue)
        {
            return LocalDemoStore.Instance.CallNext(_roomName);
        }

        string reqId = Guid.NewGuid().ToString("N");
        string canonicalRoom = ClinicRooms.Normalize(_roomName) ?? _roomName;
        try
        {
            CommandResponse resp = await SendCommandWithTimeoutAsync(
                ProtocolActions.CallNext, new CallNextPayload(canonicalRoom), reqId, 10, ct).ConfigureAwait(false);

            if (!resp.Ok)
                return new F5OpResult<F5PatientItem>(false, resp.ErrorCode, FormatError(resp.ErrorCode, resp.ErrorMessage));

            F5PatientItem? patient = null;
            if (resp.Data is { ValueKind: JsonValueKind.Object } data)
            {
                try
                {
                    CallNextResult? callRes = data.Deserialize<CallNextResult>(FrameCodec.JsonOptions);
                    if (callRes is not null)
                    {
                        if (!callRes.HasPatient || callRes.Patient is null)
                        {
                            await RefreshOrFallbackAsync(ct).ConfigureAwait(false);
                            return new F5OpResult<F5PatientItem>(false, F5ErrorCodes.EmptyQueue,
                                string.IsNullOrWhiteSpace(callRes.Note) ? $"Hàng chờ {_roomName} hiện đang trống." : callRes.Note);
                        }
                        patient = MapQueueEntry(callRes.Patient, isCalledOverride: true);
                    }
                    else
                    {
                        patient = data.Deserialize<F5PatientItem>(FrameCodec.JsonOptions);
                    }
                }
                catch (JsonException) { }
            }

            await RefreshOrFallbackAsync(ct).ConfigureAwait(false);
            string msg = patient is null
                ? $"Đã gọi lượt tiếp theo ở {_roomName}."
                : (_roomName == "P4"
                    ? $"Mời BN #{patient.QueueNumber} ({patient.FullName}) đến Quầy thuốc lấy thuốc."
                    : $"Đã gọi BN #{patient.QueueNumber} ({patient.FullName}) vào {_roomName}.");
            return new F5OpResult<F5PatientItem>(true, null, msg, patient, resp.IsDuplicate);
        }
        catch (Exception ex)
        {
            return new F5OpResult<F5PatientItem>(false, "NETWORK_ERROR", ex.Message);
        }
    }

    /// <summary>
    /// Upload file trực tiếp qua NetClient.UploadFileAsync (MsgType.FileChunk 64KB + SHA-256 trên Server thật).
    /// KHÔNG giả lập kết quả băm cục bộ để giữ trung thực tuyệt đối cho kịch bản D6.
    /// </summary>
    public async Task<FileUploadResult> UploadFileAsync(
        string filePath,
        string visitId,
        string fileCategory,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!_net.IsConnected)
        {
            throw new InvalidOperationException(
                "Chưa kết nối tới EntClinic.Server (TCP). Hãy chạy EntClinic.Server và kết nối lại để upload chunk 64KB + kiểm tra SHA-256 thật (D6).");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(90));
        return await _net.UploadFileAsync(filePath, visitId, fileCategory, progress, cts.Token).ConfigureAwait(false);
    }

    public async Task<F5OpResult<CompleteRoomResult>> CompleteRoomAsync(
        string visitId,
        FileUploadResult? uploadedFile,
        string description,
        string? clientRequestId = null,
        CancellationToken ct = default)
    {
        string reqId = string.IsNullOrWhiteSpace(clientRequestId) ? Guid.NewGuid().ToString("N") : clientRequestId;

        if (!IsUsingServerQueue)
        {
            return LocalDemoStore.Instance.CompleteRoom(_roomName, visitId, uploadedFile, description, reqId);
        }

        string canonicalRoom = ClinicRooms.Normalize(_roomName) ?? _roomName;
        var payload = new EntClinic.Protocol.CompleteRoomPayload(visitId, canonicalRoom, description, uploadedFile?.FileId);
        try
        {
            CommandResponse resp = await SendCommandWithTimeoutAsync(ProtocolActions.CompleteRoom, payload, reqId, 10, ct)
                .ConfigureAwait(false);
            if (!resp.Ok)
                return new F5OpResult<CompleteRoomResult>(false, resp.ErrorCode, FormatError(resp.ErrorCode, resp.ErrorMessage));

            CompleteRoomResult? result = null;
            if (resp.Data is not null)
            {
                try { result = resp.Data.Value.Deserialize<CompleteRoomResult>(FrameCodec.JsonOptions); }
                catch (JsonException) { }
            }

            if (result is { Patients: not null, Summary: not null })
            {
                DataUpdated?.Invoke(new F5QueueSnapshot(result.Patients, result.Summary));
            }
            else
            {
                await RefreshOrFallbackAsync(ct).ConfigureAwait(false);
            }

            string msg = result?.Message ?? $"Hoàn tất {_roomName} cho lượt {visitId}, đã chuyển về hàng chờ P1.";
            return new F5OpResult<CompleteRoomResult>(true, null, msg, result, resp.IsDuplicate);
        }
        catch (Exception ex)
        {
            return new F5OpResult<CompleteRoomResult>(false, "NETWORK_ERROR", ex.Message);
        }
    }

    public async Task<F5OpResult<DispenseMedicineResult>> DispenseMedicineAsync(
        string visitId,
        string? clientRequestId = null,
        CancellationToken ct = default)
    {
        string reqId = string.IsNullOrWhiteSpace(clientRequestId) ? Guid.NewGuid().ToString("N") : clientRequestId;

        if (!IsUsingServerQueue)
        {
            return LocalDemoStore.Instance.DispenseMedicine(visitId, reqId);
        }

        try
        {
            CommandResponse resp = await SendCommandWithTimeoutAsync(
                ProtocolActions.DispenseMedicine, new EntClinic.Protocol.DispenseMedicinePayload(visitId), reqId, 10, ct).ConfigureAwait(false);
            if (!resp.Ok)
                return new F5OpResult<DispenseMedicineResult>(false, resp.ErrorCode, FormatError(resp.ErrorCode, resp.ErrorMessage));

            DispenseMedicineResult? result = null;
            if (resp.Data is not null)
            {
                try { result = resp.Data.Value.Deserialize<DispenseMedicineResult>(FrameCodec.JsonOptions); }
                catch (JsonException) { }
            }

            if (result is { Patients: not null, Summary: not null })
            {
                DataUpdated?.Invoke(new F5QueueSnapshot(result.Patients, result.Summary));
            }
            else
            {
                await RefreshOrFallbackAsync(ct).ConfigureAwait(false);
            }

            string msg = result?.Message ?? $"Đã phát thuốc và hoàn tất lượt khám {visitId}.";
            return new F5OpResult<DispenseMedicineResult>(true, null, msg, result, resp.IsDuplicate);
        }
        catch (Exception ex)
        {
            return new F5OpResult<DispenseMedicineResult>(false, "NETWORK_ERROR", ex.Message);
        }
    }

    public async Task<F5QueueSnapshot> GetSummaryAsync(CancellationToken ct = default)
    {
        if (!IsUsingServerQueue)
        {
            var snap = LocalDemoStore.Instance.GetSnapshot();
            DataUpdated?.Invoke(snap);
            return snap;
        }

        try
        {
            CommandResponse resp = await SendCommandWithTimeoutAsync(ProtocolActions.GetQueueSnapshot, null, null, 8, ct)
                .ConfigureAwait(false);
            if (resp.Ok && resp.Data is not null)
            {
                F5QueueSnapshot? snap = TryParseServerSnapshot(resp.Data.Value);
                if (snap is not null)
                {
                    DataUpdated?.Invoke(snap);
                    return snap;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"Lỗi lấy tổng kết D7 từ Server: {ex.Message}");
        }

        await RefreshOrFallbackAsync(ct).ConfigureAwait(false);
        return LocalDemoStore.Instance.GetSnapshot();
    }

    public void AttachRecordIfLocalDemo(string visitId, FileUploadResult uploaded, string description)
    {
        if (!IsUsingServerQueue)
        {
            LocalDemoStore.Instance.AttachRecord(_roomName, visitId, uploaded, description);
        }
    }

    public void ResetLocalDemoSeed() => LocalDemoStore.Instance.ResetSeed();

    private void SwitchToLocalDemo()
    {
        bool changed = IsUsingServerQueue;
        IsUsingServerQueue = false;
        if (changed) QueueModeChanged?.Invoke(false);
        else QueueModeChanged?.Invoke(false);
        DataUpdated?.Invoke(LocalDemoStore.Instance.GetSnapshot());
    }

    private async Task<CommandResponse> SendCommandWithTimeoutAsync(
        string action, object? data, string? reqId, int timeoutSeconds, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        return await _net.SendCommandAsync(action, data, reqId, cts.Token).ConfigureAwait(false);
    }

    private void OnNetConnectionStateChanged(bool connected, string message)
    {
        ConnectionStateChanged?.Invoke(connected, message);
        Log($"[TCP] {message}");
        if (connected)
        {
            // Chạy tách thread để không giữ _connectLock của NetClient
            _ = Task.Run(() => RefreshOrFallbackAsync());
        }
    }

    private void OnNetEventReceived(ServerEvent evt)
    {
        try
        {
            switch (evt.EventType)
            {
                case ProtocolEvents.FileUploaded:
                    if (evt.Data is not null)
                    {
                        FileUploadResult? file = evt.Data.Value.Deserialize<FileUploadResult>(FrameCodec.JsonOptions);
                        if (file is not null)
                        {
                            Log($"[BROADCAST FILE_UPLOADED] visit={file.VisitId} | {file.FileName} ({MedicalSampleGenerator.FormatBytes(file.FileSize)}) | SHA256={file.Sha256[..12]}...");
                        }
                    }
                    break;

                case ProtocolEvents.PatientRegistered:
                    if (evt.Data is not null)
                    {
                        RegisterPatientResult? reg = evt.Data.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions);
                        if (reg is not null)
                        {
                            Log($"[BROADCAST PATIENT_REGISTERED] #{reg.QueueNumber} {reg.FullName} ({reg.VisitId}) -> {reg.Status}");
                        }
                    }
                    if (IsUsingServerQueue) _ = Task.Run(() => RefreshOrFallbackAsync());
                    break;

                case ProtocolEvents.NextCalled:
                case ProtocolEvents.SystemNotice:
                    Log($"[BROADCAST {evt.EventType}] {evt.Data?.GetRawText()}");
                    if (IsUsingServerQueue) _ = Task.Run(() => RefreshOrFallbackAsync());
                    break;

                case ProtocolEvents.PatientStatusChanged:
                case ProtocolEvents.PrescriptionIssued:
                case F5Events.QueueUpdated:
                case F5Events.RoomCompleted:
                case F5Events.MedicineDispensed:
                    Log($"[BROADCAST {evt.EventType}] Đồng bộ hàng chờ từ Server.");
                    if (evt.Data is not null)
                    {
                        F5QueueSnapshot? snap = TryParseServerSnapshot(evt.Data.Value);
                        if (snap is not null && snap.Patients.Count > 0)
                        {
                            IsUsingServerQueue = true;
                            QueueModeChanged?.Invoke(true);
                            DataUpdated?.Invoke(snap);
                            return;
                        }
                    }
                    if (IsUsingServerQueue) _ = Task.Run(() => RefreshOrFallbackAsync());
                    break;
            }
        }
        catch (Exception ex)
        {
            Log($"[Cảnh báo giải mã Event {evt.EventType}] {ex.Message}");
        }
    }

    private void OnLocalStoreChanged(F5QueueSnapshot snapshot)
    {
        if (!IsUsingServerQueue)
        {
            DataUpdated?.Invoke(snapshot);
        }
    }

    private void Log(string msg) => LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {msg}");

    private static F5QueueSnapshot? TryParseServerSnapshot(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Canonical server DTO: QueueSnapshotResult (Room1..Room4 + AllVisits)
        if (json.TryGetProperty("allVisits", out _) || json.TryGetProperty("AllVisits", out _))
        {
            try
            {
                QueueSnapshotResult? serverSnap = json.Deserialize<QueueSnapshotResult>(FrameCodec.JsonOptions);
                if (serverSnap is not null)
                {
                    return MapFromServerSnapshot(serverSnap);
                }
            }
            catch (JsonException) { }
        }

        // Legacy F5 snapshot fallback (Patients + Summary)
        if (json.TryGetProperty("patients", out _) || json.TryGetProperty("Patients", out _))
        {
            try
            {
                return json.Deserialize<F5QueueSnapshot>(FrameCodec.JsonOptions);
            }
            catch (JsonException) { }
        }

        return null;
    }

    private static F5QueueSnapshot MapFromServerSnapshot(QueueSnapshotResult snap)
    {
        var activeVisitIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in snap.Room1.ActivePatients) activeVisitIds.Add(e.VisitId);
        foreach (var e in snap.Room2.ActivePatients) activeVisitIds.Add(e.VisitId);
        foreach (var e in snap.Room3.ActivePatients) activeVisitIds.Add(e.VisitId);
        foreach (var e in snap.Room4.ActivePatients) activeVisitIds.Add(e.VisitId);

        var patients = snap.AllVisits
            .Select(e => MapQueueEntry(e, isCalledOverride: activeVisitIds.Contains(e.VisitId) || e.CalledAtUtc.HasValue))
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.QueueNumber)
            .ToList();

        int cP1 = patients.Count(p => p.Status == PatientStatus.CHO_PHONG_1);
        int cDkP1 = patients.Count(p => p.Status == PatientStatus.DANG_KHAM_P1);
        int cP2 = patients.Count(p => p.Status == PatientStatus.CHO_PHONG_2);
        int cP3 = patients.Count(p => p.Status == PatientStatus.CHO_PHONG_3);
        int cBack = patients.Count(p => p.Status == PatientStatus.DA_QUAY_LAI_P1);
        int cThuoc = patients.Count(p => p.Status == PatientStatus.CHO_QUAY_THUOC);
        int cDone = patients.Count(p => p.Status == PatientStatus.HOAN_TAT);
        int stuck = patients.Count(p => !p.Status.IsValid() || (p.Status == PatientStatus.CHO_QUAY_THUOC && p.Prescription is null));
        int dup = patients.GroupBy(p => p.QueueNumber).Count(g => g.Count() > 1);
        int sum = cP1 + cDkP1 + cP2 + cP3 + cBack + cThuoc + cDone;

        var summary = new F5SummaryReport(
            patients.Count, cP1, cDkP1, cP2, cP3, cBack, cThuoc, cDone,
            stuck, dup, sum == patients.Count && stuck == 0 && dup == 0);

        return new F5QueueSnapshot(patients, summary);
    }

    private static F5PatientItem MapQueueEntry(QueueEntryDto e, bool isCalledOverride)
    {
        string entrySource = !string.IsNullOrWhiteSpace(e.RoutingReason) &&
                             e.RoutingReason.Contains("chỉ định", StringComparison.OrdinalIgnoreCase)
            ? "CHI_DINH_CU_D3"
            : (e.Status is PatientStatus.CHO_PHONG_2 or PatientStatus.CHO_PHONG_3 or PatientStatus.CHO_QUAY_THUOC
                ? "TU_P1"
                : "DANG_KY_MOI");

        F5PrescriptionItem? rx = e.HasPrescription
            ? new F5PrescriptionItem(
                PrescriptionId: $"RX-{e.VisitId}",
                VisitId: e.VisitId,
                Diagnosis: "Đã có toa thuốc trên Server",
                Medications: ["Xem chi tiết toa thuốc ở Phòng 1 / CSDL"],
                FollowUpDate: e.FollowUpDate,
                NextVisitOrder: e.FollowUpOrderRoom switch
                {
                    ClinicRooms.Room2 => "AUDIOMETRY",
                    ClinicRooms.Room3 => "ENDOSCOPY",
                    _ => "NONE"
                },
                CreatedAtUtc: e.CalledAtUtc ?? e.RegisteredAtUtc)
            : null;

        int sortOrder = e.PositionInQueue > 0 ? e.PositionInQueue * 10 : e.QueueNumber * 10;

        return new F5PatientItem(
            VisitId: e.VisitId,
            PatientCode: e.PatientCode,
            FullName: e.FullName,
            QueueNumber: e.QueueNumber,
            HasAppointment: e.HasAppointment,
            Status: e.Status,
            SortOrder: sortOrder,
            IsCalled: isCalledOverride,
            EntrySource: entrySource,
            HasAudiometryDone: e.HasDoneAudiometry,
            HasEndoscopyDone: e.HasDoneEndoscopy,
            Prescription: rx,
            Records: [],
            RegisteredAtUtc: e.RegisteredAtUtc);
    }

    private static string FormatError(string? code, string? msg)
        => string.IsNullOrWhiteSpace(code) ? (msg ?? "Lỗi không xác định") : $"[{code}] {msg}";

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _net.ConnectionStateChanged -= OnNetConnectionStateChanged;
        _net.EventReceived -= OnNetEventReceived;
        LocalDemoStore.Instance.Changed -= OnLocalStoreChanged;
        await _net.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Bộ nhớ mẫu cục bộ 20 BN đủ 6 trạng thái (D4/D2/D3/D7) — chia sẻ tức thời giữa P2, P3, P4 trong cùng tiến trình
/// khi EntClinic.Server chưa hoàn tất 4 action nghiệp vụ của F2/F3.
/// </summary>
internal sealed class LocalDemoStore
{
    public static LocalDemoStore Instance { get; } = new();

    private readonly object _lock = new();
    private readonly List<F5PatientItem> _patients = [];
    private readonly Dictionary<string, object> _idempotency = new(StringComparer.Ordinal);

    public event Action<F5QueueSnapshot>? Changed;

    private LocalDemoStore() => ResetSeedInternal();

    public F5QueueSnapshot GetSnapshot()
    {
        lock (_lock) return BuildSnapshotUnlocked();
    }

    public void ResetSeed()
    {
        F5QueueSnapshot snap;
        lock (_lock)
        {
            ResetSeedInternal();
            snap = BuildSnapshotUnlocked();
        }
        Changed?.Invoke(snap);
    }

    public F5OpResult<F5PatientItem> CallNext(string roomName)
    {
        PatientStatus target = roomName switch
        {
            "P2" => PatientStatus.CHO_PHONG_2,
            "P3" => PatientStatus.CHO_PHONG_3,
            "P4" => PatientStatus.CHO_QUAY_THUOC,
            _ => PatientStatus.CHO_PHONG_1
        };

        F5QueueSnapshot snap;
        F5PatientItem chosen;
        lock (_lock)
        {
            int nextIdx = -1;
            int minSort = int.MaxValue;
            int minQueue = int.MaxValue;
            for (int i = 0; i < _patients.Count; i++)
            {
                var p = _patients[i];
                if (p.Status == target && !p.IsCalled &&
                    (p.SortOrder < minSort || (p.SortOrder == minSort && p.QueueNumber < minQueue)))
                {
                    minSort = p.SortOrder;
                    minQueue = p.QueueNumber;
                    nextIdx = i;
                }
            }

            if (nextIdx < 0)
            {
                var already = _patients.FirstOrDefault(p => p.Status == target && p.IsCalled);
                if (already is not null)
                {
                    return new F5OpResult<F5PatientItem>(true, null,
                        $"Hiện đang gọi BN #{already.QueueNumber} ({already.FullName}).", already);
                }
                return new F5OpResult<F5PatientItem>(false, F5ErrorCodes.EmptyQueue,
                    $"Hàng chờ {roomName} hiện đang trống.");
            }

            for (int i = 0; i < _patients.Count; i++)
            {
                if (_patients[i].Status == target && _patients[i].IsCalled)
                {
                    _patients[i] = _patients[i] with { IsCalled = false };
                }
            }

            chosen = _patients[nextIdx] with { IsCalled = true };
            _patients[nextIdx] = chosen;
            snap = BuildSnapshotUnlocked();
        }

        Changed?.Invoke(snap);
        string msg = roomName == "P4"
            ? $"Mời BN #{chosen.QueueNumber} ({chosen.FullName}) đến Quầy thuốc lấy thuốc."
            : $"Đã gọi BN #{chosen.QueueNumber} ({chosen.FullName}) vào {roomName}.";
        return new F5OpResult<F5PatientItem>(true, null, msg, chosen);
    }

    public void AttachRecord(string roomName, string visitId, FileUploadResult uploaded, string description)
    {
        F5QueueSnapshot? snap = null;
        lock (_lock)
        {
            int idx = _patients.FindIndex(p => p.VisitId == visitId);
            if (idx >= 0)
            {
                var p = _patients[idx];
                var records = new List<F5MedicalRecordItem>(p.Records)
                {
                    new(uploaded.FileId, visitId, roomName, uploaded.FileCategory, uploaded.FileName,
                        uploaded.RelativePath, uploaded.FileSize, uploaded.Sha256, description, uploaded.UploadedAtUtc)
                };
                _patients[idx] = p with { Records = records };
                snap = BuildSnapshotUnlocked();
            }
        }
        if (snap is not null) Changed?.Invoke(snap);
    }

    public F5OpResult<CompleteRoomResult> CompleteRoom(
        string roomName, string visitId, FileUploadResult? uploadedFile, string description, string reqId)
    {
        F5QueueSnapshot snap;
        F5OpResult<CompleteRoomResult> result;
        lock (_lock)
        {
            if (_idempotency.TryGetValue(reqId, out object? cached) && cached is CompleteRoomResult prev)
            {
                return new F5OpResult<CompleteRoomResult>(true, null, prev.Message, prev, IsDuplicate: true);
            }

            int idx = _patients.FindIndex(p => p.VisitId == visitId);
            if (idx < 0)
                return new F5OpResult<CompleteRoomResult>(false, ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám {visitId}.");

            PatientStatus expected = roomName == "P2" ? PatientStatus.CHO_PHONG_2 : PatientStatus.CHO_PHONG_3;
            var p = _patients[idx];
            if (p.Status != expected)
                return new F5OpResult<CompleteRoomResult>(false, F5ErrorCodes.InvalidState,
                    $"Không thể hoàn tất {roomName}: BN đang ở {p.Status}, không phải {expected}.");

            var records = new List<F5MedicalRecordItem>(p.Records);
            if (uploadedFile is not null)
            {
                int existIdx = records.FindIndex(r => r.FileId == uploadedFile.FileId);
                var rec = new F5MedicalRecordItem(uploadedFile.FileId, visitId, roomName, uploadedFile.FileCategory,
                    uploadedFile.FileName, uploadedFile.RelativePath, uploadedFile.FileSize, uploadedFile.Sha256,
                    description, uploadedFile.UploadedAtUtc);
                if (existIdx >= 0) records[existIdx] = rec;
                else records.Add(rec);
            }

            int newSortOrder = CalculateMockReturnSortOrderUnlocked();
            bool isP2 = roomName == "P2";
            var updated = p with
            {
                Status = PatientStatus.DA_QUAY_LAI_P1,
                IsCalled = false,
                SortOrder = newSortOrder,
                HasAudiometryDone = isP2 || p.HasAudiometryDone,
                HasEndoscopyDone = !isP2 || p.HasEndoscopyDone,
                Records = records
            };
            _patients[idx] = updated;

            int posInP1 = _patients
                .Where(x => x.Status is PatientStatus.CHO_PHONG_1 or PatientStatus.DA_QUAY_LAI_P1)
                .OrderBy(x => x.SortOrder).ThenBy(x => x.QueueNumber)
                .ToList()
                .FindIndex(x => x.VisitId == visitId) + 1;

            snap = BuildSnapshotUnlocked();
            string msg = $"Hoàn tất {roomName} cho BN #{updated.QueueNumber} ({updated.FullName}). Đã chuyển về hàng chờ P1 (vị trí minh họa #{posInP1}).";
            var payload = new CompleteRoomResult(visitId, roomName, PatientStatus.DA_QUAY_LAI_P1, posInP1, msg, updated, snap.Patients, snap.Summary);
            _idempotency[reqId] = payload;
            result = new F5OpResult<CompleteRoomResult>(true, null, msg, payload);
        }

        Changed?.Invoke(snap);
        return result;
    }

    public F5OpResult<DispenseMedicineResult> DispenseMedicine(string visitId, string reqId)
    {
        F5QueueSnapshot snap;
        F5OpResult<DispenseMedicineResult> result;
        lock (_lock)
        {
            if (_idempotency.TryGetValue(reqId, out object? cached) && cached is DispenseMedicineResult prev)
            {
                return new F5OpResult<DispenseMedicineResult>(true, null, prev.Message, prev, IsDuplicate: true);
            }

            int idx = _patients.FindIndex(p => p.VisitId == visitId);
            if (idx < 0)
                return new F5OpResult<DispenseMedicineResult>(false, ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám {visitId}.");

            var p = _patients[idx];
            if (p.Status == PatientStatus.HOAN_TAT)
                return new F5OpResult<DispenseMedicineResult>(false, F5ErrorCodes.AlreadyDispensed,
                    $"BN #{p.QueueNumber} ({p.FullName}) đã được phát thuốc và hoàn tất trước đó.");

            if (p.Status != PatientStatus.CHO_QUAY_THUOC || p.Prescription is null)
                return new F5OpResult<DispenseMedicineResult>(false, F5ErrorCodes.NoPrescription,
                    $"TỪ CHỐI PHÁT THUỐC (D7): BN #{p.QueueNumber} ({p.FullName}) đang ở trạng thái '{p.Status}' ({p.Status.ToDisplayText()}), CHƯA có toa thuốc từ Phòng 1!");

            var nowUtc = DateTimeOffset.UtcNow;
            var updated = p with { Status = PatientStatus.HOAN_TAT, IsCalled = false, CompletedAtUtc = nowUtc };
            _patients[idx] = updated;
            snap = BuildSnapshotUnlocked();

            string msg = $"Đã phát thuốc và hoàn tất lượt khám cho BN #{updated.QueueNumber} ({updated.FullName}).";
            var payload = new DispenseMedicineResult(visitId, PatientStatus.HOAN_TAT, nowUtc, msg, updated, snap.Patients, snap.Summary);
            _idempotency[reqId] = payload;
            result = new F5OpResult<DispenseMedicineResult>(true, null, msg, payload);
        }

        Changed?.Invoke(snap);
        return result;
    }

    private int CalculateMockReturnSortOrderUnlocked()
    {
        var waiting = _patients
            .Where(p => p.Status is PatientStatus.CHO_PHONG_1 or PatientStatus.DA_QUAY_LAI_P1)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.QueueNumber)
            .ToList();
        return waiting.Count switch
        {
            0 => 10,
            1 => waiting[0].SortOrder + 5,
            _ => waiting[0].SortOrder + 1 // Minh họa xen kẽ 1:1 (khi nối Server thật, F2 quyết định vị trí chính xác)
        };
    }

    private F5QueueSnapshot BuildSnapshotUnlocked()
    {
        int cP1 = _patients.Count(p => p.Status == PatientStatus.CHO_PHONG_1);
        int cDkP1 = _patients.Count(p => p.Status == PatientStatus.DANG_KHAM_P1);
        int cP2 = _patients.Count(p => p.Status == PatientStatus.CHO_PHONG_2);
        int cP3 = _patients.Count(p => p.Status == PatientStatus.CHO_PHONG_3);
        int cBack = _patients.Count(p => p.Status == PatientStatus.DA_QUAY_LAI_P1);
        int cThuoc = _patients.Count(p => p.Status == PatientStatus.CHO_QUAY_THUOC);
        int cDone = _patients.Count(p => p.Status == PatientStatus.HOAN_TAT);
        int stuck = _patients.Count(p => !p.Status.IsValid() || (p.Status == PatientStatus.CHO_QUAY_THUOC && p.Prescription is null));
        int dup = _patients.GroupBy(p => p.QueueNumber).Count(g => g.Count() > 1);
        int sum = cP1 + cDkP1 + cP2 + cP3 + cBack + cThuoc + cDone;

        var summary = new F5SummaryReport(_patients.Count, cP1, cDkP1, cP2, cP3, cBack, cThuoc, cDone,
            stuck, dup, sum == _patients.Count && stuck == 0 && dup == 0);
        return new F5QueueSnapshot(_patients.OrderBy(p => p.SortOrder).ThenBy(p => p.QueueNumber).ToList(), summary);
    }

    private void ResetSeedInternal()
    {
        _patients.Clear();
        _idempotency.Clear();
        var today = DateTimeOffset.Now;

        void Add(string vid, string code, string name, int q, bool appt, PatientStatus st, int sort, string src,
            bool called = false, bool audioDone = false, bool endoDone = false, F5PrescriptionItem? rx = null)
        {
            _patients.Add(new F5PatientItem(vid, code, name, q, appt, st, sort, called, src,
                audioDone, endoDone, rx, [], today.AddMinutes(-90 + q * 2)));
        }

        // 4 CHO_PHONG_1 (test D7 tu choi phat thuoc)
        Add("V001", "BN001", "Nguyễn Văn An", 1, true, PatientStatus.CHO_PHONG_1, 10, "DANG_KY_MOI");
        Add("V002", "BN002", "Trần Thị Bình", 2, false, PatientStatus.CHO_PHONG_1, 20, "DANG_KY_MOI");
        Add("V003", "BN003", "Lê Hoàng Cường", 3, true, PatientStatus.CHO_PHONG_1, 30, "DANG_KY_MOI");
        Add("V004", "BN004", "Phạm Minh Dung", 4, false, PatientStatus.CHO_PHONG_1, 40, "DANG_KY_MOI");

        // 1 DANG_KHAM_P1
        Add("V005", "BN005", "Hoàng Quốc Em", 5, true, PatientStatus.DANG_KHAM_P1, 5, "DANG_KY_MOI", called: true);

        // 3 CHO_PHONG_2
        Add("V006", "BN006", "Vũ Thị Phương", 6, true, PatientStatus.CHO_PHONG_2, 10, "CHI_DINH_CU_D3");
        Add("V007", "BN007", "Đặng Đức Giang", 7, false, PatientStatus.CHO_PHONG_2, 20, "TU_P1");
        Add("V008", "BN008", "Bùi Ngọc Hà", 8, true, PatientStatus.CHO_PHONG_2, 30, "TU_P1");

        // 4 CHO_PHONG_3 (BN B chi dinh noi soi treo tu toa cu -> D3)
        Add("V009", "BN009", "Đỗ Gia Huy (BN B - D3)", 9, true, PatientStatus.CHO_PHONG_3, 10, "CHI_DINH_CU_D3");
        Add("V010", "BN010", "Ngô Thùy Khánh", 10, false, PatientStatus.CHO_PHONG_3, 20, "TU_P1");
        Add("V011", "BN011", "Dương Quang Lâm", 11, true, PatientStatus.CHO_PHONG_3, 30, "TU_P1");
        Add("V012", "BN012", "Hồ Mỹ Linh", 12, false, PatientStatus.CHO_PHONG_3, 40, "TU_P1");

        // 4 DA_QUAY_LAI_P1
        Add("V013", "BN013", "Lý Thành Nam", 13, true, PatientStatus.DA_QUAY_LAI_P1, 15, "TU_P1", audioDone: true);
        Add("V014", "BN014", "Mai Phương Oanh", 14, false, PatientStatus.DA_QUAY_LAI_P1, 25, "TU_P1", endoDone: true);
        Add("V015", "BN015", "Phan Trọng Phúc", 15, true, PatientStatus.DA_QUAY_LAI_P1, 35, "TU_P1", audioDone: true);
        Add("V016", "BN016", "Trương Bảo Quyên", 16, false, PatientStatus.DA_QUAY_LAI_P1, 45, "TU_P1", endoDone: true);

        // 4 CHO_QUAY_THUOC (co toa thuoc day du cho D7)
        Add("V017", "BN017", "Đinh Hữu Sang", 17, true, PatientStatus.CHO_QUAY_THUOC, 10, "TU_P1",
            rx: new F5PrescriptionItem("RX017", "V017", "Viêm mũi xoang cấp",
                ["Amoxicillin/Clavulanate 875/125mg (2 viên/ngày x 7 ngày)", "Xịt mũi nước muối biển ưu trương (3 lần/ngày)", "Paracetamol 500mg khi sốt"],
                today.AddDays(7).ToString("yyyy-MM-dd"), "ENDOSCOPY", today.AddMinutes(-20)));

        Add("V018", "BN018", "Nguyễn Thảo Tâm", 18, false, PatientStatus.CHO_QUAY_THUOC, 20, "TU_P1",
            rx: new F5PrescriptionItem("RX018", "V018", "Viêm tai giữa tiết dịch nhẹ",
                ["Cefuroxim 500mg (2 viên/ngày x 5 ngày)", "Otrivin 0.1% nhỏ mũi trước ngủ"],
                today.AddDays(14).ToString("yyyy-MM-dd"), "AUDIOMETRY", today.AddMinutes(-15)));

        Add("V019", "BN019", "Cao Minh Uyên", 19, true, PatientStatus.CHO_QUAY_THUOC, 30, "TU_P1",
            rx: new F5PrescriptionItem("RX019", "V019", "Viêm họng hạt mạn",
                ["Nước súc họng Chlorhexidine 0.12% (2 lần/ngày)", "Desloratadine 5mg (1 viên tối)"],
                today.AddDays(10).ToString("yyyy-MM-dd"), "NONE", today.AddMinutes(-10)));

        Add("V020", "BN020", "Võ Tuấn Việt", 20, false, PatientStatus.CHO_QUAY_THUOC, 40, "TU_P1",
            rx: new F5PrescriptionItem("RX020", "V020", "Ù tai hai bên cần theo dõi",
                ["Betahistine 16mg (2 viên/ngày)", "Vitamin B1-B6-B12 (1 viên/ngày)"],
                today.AddDays(21).ToString("yyyy-MM-dd"), "AUDIOMETRY", today.AddMinutes(-5)));
    }
}
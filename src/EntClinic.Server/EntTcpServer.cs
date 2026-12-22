using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EntClinic.Protocol;
using EntClinic.Server.Database;
using EntClinic.Server.Scheduling;

namespace EntClinic.Server;

/// <summary>
/// Asynchronous raw TCP server using custom Big-Endian length-prefixed framing.
/// Supports 5+ concurrent LAN clients, real-time broadcasting, idempotent command handling,
/// and non-blocking chunked file uploads.
/// </summary>
public sealed class EntTcpServer : IAsyncDisposable
{
    private readonly ServerOptions _options;
    private readonly IClinicRepository _repository;
    private readonly FileTransferManager _fileTransfers;
    private readonly ConcurrentDictionary<string, ClientSession> _clients = new();
    private readonly SemaphoreSlim _chunkConcurrency = new(8, 8);
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _listener;
    private Task? _acceptLoopTask;

    public int BoundPort { get; private set; }
    public int ConnectedClientCount => _clients.Count;

    public EntTcpServer(ServerOptions options, IClinicRepository repository)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _fileTransfers = new FileTransferManager(options.StorageDirectory, options.MaxUploadFileSize, repository);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("Server is already running.");
        }

        _listener = new TcpListener(_options.BindAddress, _options.Port);
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Broadcasts an event frame (<see cref="MsgType.Event"/>) to all active clients concurrently.
    /// Disconnected or broken clients are removed automatically without affecting healthy sessions.
    /// </summary>
    public async Task BroadcastEventAsync(ServerEvent serverEvent, CancellationToken cancellationToken = default)
    {
        byte[] encoded = FrameCodec.Encode(FrameCodec.CreateJsonFrame(MsgType.Event, serverEvent));
        var tasks = new List<Task>(_clients.Count);

        foreach (KeyValuePair<string, ClientSession> entry in _clients)
        {
            tasks.Add(SendOrRemoveAsync(entry.Key, entry.Value, encoded, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task SendOrRemoveAsync(string sessionId, ClientSession session, byte[] encodedFrame, CancellationToken cancellationToken)
    {
        try
        {
            await session.SendRawFrameAsync(encodedFrame, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            RemoveAndDisposeClient(sessionId);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _listener is not null)
        {
            TcpClient tcpClient;
            try
            {
                tcpClient = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                continue;
            }

            tcpClient.NoDelay = true;
            string sessionId = Guid.NewGuid().ToString("N");
            var session = new ClientSession(sessionId, tcpClient);
            _clients[sessionId] = session;

            _ = Task.Run(() => HandleClientLoopAsync(session, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientLoopAsync(ClientSession session, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                PacketFrame? frame = await FrameCodec.ReadFrameAsync(session.Stream, cancellationToken).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                switch (frame.MsgType)
                {
                    case MsgType.Command:
                        CommandRequest request = FrameCodec.DeserializeJson<CommandRequest>(frame);
                        CommandResponse response = await ProcessCommandAsync(request, cancellationToken).ConfigureAwait(false);
                        await session.SendFrameAsync(FrameCodec.CreateJsonFrame(MsgType.Response, response), cancellationToken)
                            .ConfigureAwait(false);
                        break;

                    case MsgType.FileChunk:
                        FileChunkPacket chunk = FileChunkPacket.FromPayload(frame.Payload);
                        // Offload bounded disk I/O and SHA-256 verification so the socket loop stays responsive.
                        _ = Task.Run(async () =>
                        {
                            CommandResponse ack;
                            await _chunkConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
                                ack = await _fileTransfers.HandleChunkAsync(chunk, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                ack = Error(chunk.RequestId, ProtocolErrorCodes.FileTransferError, "Failed to process file chunk.");
                            }
                            finally
                            {
                                _chunkConcurrency.Release();
                            }

                            try
                            {
                                await session.SendFrameAsync(FrameCodec.CreateJsonFrame(MsgType.Response, ack), cancellationToken)
                                    .ConfigureAwait(false);

                                if (ack.Ok && ack.Data is not null)
                                {
                                    ChunkAckResult? chunkAck = ack.Data.Value.Deserialize<ChunkAckResult>(FrameCodec.JsonOptions);
                                    if (chunkAck is { Completed: true, File: not null } && !ack.IsDuplicate)
                                    {
                                        var evtData = JsonSerializer.SerializeToElement(chunkAck.File, FrameCodec.JsonOptions);
                                        await BroadcastEventAsync(
                                            new ServerEvent(ProtocolEvents.FileUploaded, DateTimeOffset.UtcNow, evtData),
                                            cancellationToken).ConfigureAwait(false);
                                    }
                                }
                            }
                            catch (Exception)
                            {
                                RemoveAndDisposeClient(session.SessionId);
                            }
                        }, CancellationToken.None);
                        break;

                    default:
                        var badType = new CommandResponse(
                            string.Empty,
                            Ok: false,
                            ErrorCode: ProtocolErrorCodes.BadRequest,
                            ErrorMessage: $"Unexpected client frame type: {frame.MsgType}.");
                        await session.SendFrameAsync(FrameCodec.CreateJsonFrame(MsgType.Response, badType), cancellationToken)
                            .ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception)
        {
            // Normal disconnect, reset, or malformed frame — clean up session safely.
        }
        finally
        {
            RemoveAndDisposeClient(session.SessionId);
        }
    }

    private async Task<CommandResponse> ProcessCommandAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ClientRequestId))
        {
            return new CommandResponse(
                string.Empty,
                Ok: false,
                ErrorCode: ProtocolErrorCodes.MissingRequestId,
                ErrorMessage: "clientRequestId is required for all commands.");
        }

        if (string.IsNullOrWhiteSpace(request.Action))
        {
            return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "action is required.");
        }

        try
        {
            switch (request.Action.ToUpperInvariant())
            {
                case ProtocolActions.Ping:
                    var pong = JsonSerializer.SerializeToElement(
                        new { serverTimeUtc = DateTimeOffset.UtcNow, connectedClients = ConnectedClientCount },
                        FrameCodec.JsonOptions);
                    return new CommandResponse(request.ClientRequestId, Ok: true, Data: pong);

                case ProtocolActions.RegisterPatient:
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Missing registration payload.");
                    }

                    RegisterPatientPayload? regPayload = request.Data.Value.Deserialize<RegisterPatientPayload>(FrameCodec.JsonOptions);
                    if (regPayload is null || string.IsNullOrWhiteSpace(regPayload.PatientCode) || string.IsNullOrWhiteSpace(regPayload.FullName))
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "patientCode and fullName are required.");
                    }

                    (RegisterPatientResult result, bool isDuplicate) = await _repository
                        .RegisterPatientIdempotentAsync(request.ClientRequestId, regPayload, cancellationToken)
                        .ConfigureAwait(false);

                    JsonElement resultJson = JsonSerializer.SerializeToElement(result, FrameCodec.JsonOptions);
                    if (!isDuplicate)
                    {
                        await BroadcastEventAsync(
                            new ServerEvent(ProtocolEvents.PatientRegistered, DateTimeOffset.UtcNow, resultJson),
                            cancellationToken).ConfigureAwait(false);
                    }

                    return new CommandResponse(request.ClientRequestId, Ok: true, Data: resultJson, IsDuplicate: isDuplicate);

                case ProtocolActions.CallNext:
                {
                    string room = request.Data?.Deserialize<CallNextPayload>(FrameCodec.JsonOptions)?.RoomName ?? ClinicRooms.Room1;
                    WorkflowResult<CallNextResult> callOutcome = await _repository
                        .CallNextAsync(request.ClientRequestId, room, cancellationToken)
                        .ConfigureAwait(false);

                    if (!callOutcome.Ok || callOutcome.Data is null)
                    {
                        return Error(request.ClientRequestId, callOutcome.ErrorCode ?? ProtocolErrorCodes.BadRequest,
                            callOutcome.ErrorMessage ?? "Không thể gọi số tiếp theo.");
                    }

                    JsonElement callJson = JsonSerializer.SerializeToElement(callOutcome.Data, FrameCodec.JsonOptions);
                    if (!callOutcome.IsDuplicate && callOutcome.Data.HasPatient)
                    {
                        await BroadcastEventAsync(
                            new ServerEvent(ProtocolEvents.NextCalled, DateTimeOffset.UtcNow, callJson),
                            cancellationToken).ConfigureAwait(false);
                    }

                    return new CommandResponse(request.ClientRequestId, Ok: true, Data: callJson, IsDuplicate: callOutcome.IsDuplicate);
                }

                case ProtocolActions.GetQueueSnapshot:
                {
                    QueueSnapshotResult snapshot = await _repository.GetClinicQueueSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    return new CommandResponse(
                        request.ClientRequestId,
                        Ok: true,
                        Data: JsonSerializer.SerializeToElement(snapshot, FrameCodec.JsonOptions));
                }

                case ClinicActions.GetClinicState:
                {
                    QueueSnapshotResult snapshot = await _repository.GetClinicQueueSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    ClinicStateResult state = MapToClinicState(snapshot);
                    return new CommandResponse(
                        request.ClientRequestId,
                        Ok: true,
                        Data: JsonSerializer.SerializeToElement(state, FrameCodec.JsonOptions));
                }

                case ClinicActions.SearchPatients:
                {
                    string query = request.Data?.Deserialize<SearchPatientsPayload>(FrameCodec.JsonOptions)?.Query ?? string.Empty;
                    SearchPatientsResult found = await _repository.SearchPatientsAsync(query, cancellationToken).ConfigureAwait(false);
                    return new CommandResponse(
                        request.ClientRequestId,
                        Ok: true,
                        Data: JsonSerializer.SerializeToElement(found, FrameCodec.JsonOptions));
                }

                case ClinicActions.GetPatientHistory:
                {
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "patientCode là bắt buộc.");
                    }

                    GetPatientHistoryPayload? histPayload = request.Data.Value.Deserialize<GetPatientHistoryPayload>(FrameCodec.JsonOptions);
                    if (histPayload is null || string.IsNullOrWhiteSpace(histPayload.PatientCode))
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "patientCode là bắt buộc.");
                    }

                    PatientHistorySnapshot? history = await _repository
                        .GetPatientHistoryAsync(histPayload.PatientCode, cancellationToken)
                        .ConfigureAwait(false);
                    if (history is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.NotFound,
                            $"Không tìm thấy hồ sơ bệnh nhân '{histPayload.PatientCode}'.");
                    }

                    PatientHistoryResult mapped = MapToPatientHistoryResult(history, histPayload.VisitId);
                    return new CommandResponse(
                        request.ClientRequestId,
                        Ok: true,
                        Data: JsonSerializer.SerializeToElement(mapped, FrameCodec.JsonOptions));
                }

                case ClinicActions.OrderDiagnostic:
                {
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Thiếu dữ liệu chỉ định cận lâm sàng.");
                    }

                    OrderDiagnosticPayload? diagPayload = request.Data.Value.Deserialize<OrderDiagnosticPayload>(FrameCodec.JsonOptions);
                    if (diagPayload is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Dữ liệu chỉ định không hợp lệ.");
                    }

                    WorkflowResult<VisitTransitionResult> outcome = await _repository
                        .OrderParaclinicalAsync(
                            request.ClientRequestId,
                            new OrderParaclinicalPayload(diagPayload.VisitId, diagPayload.TargetRoom, diagPayload.Note),
                            cancellationToken)
                        .ConfigureAwait(false);

                    return await FinalizeTransitionResponseAsync(
                        request.ClientRequestId, outcome, extraEventType: null, cancellationToken).ConfigureAwait(false);
                }

                case ClinicActions.CreatePrescription:
                {
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Thiếu dữ liệu kê toa thuốc.");
                    }

                    CreatePrescriptionPayload? createRx = request.Data.Value.Deserialize<CreatePrescriptionPayload>(FrameCodec.JsonOptions);
                    if (createRx is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Dữ liệu kê toa không hợp lệ.");
                    }

                    var issuePayload = new IssuePrescriptionPayload(
                        VisitId: createRx.VisitId,
                        Diagnosis: "Chẩn đoán Phòng 1",
                        Medications: createRx.Medications,
                        Notes: null,
                        FollowUpOrderRoom: createRx.NextVisitOrderRoom,
                        FollowUpDate: createRx.FollowUpDate?.ToString("yyyy-MM-dd"));

                    WorkflowResult<VisitTransitionResult> outcome = await _repository
                        .IssuePrescriptionAsync(request.ClientRequestId, issuePayload, cancellationToken)
                        .ConfigureAwait(false);

                    return await FinalizeTransitionResponseAsync(
                        request.ClientRequestId, outcome, extraEventType: ProtocolEvents.PrescriptionIssued, cancellationToken).ConfigureAwait(false);
                }

                case ClinicActions.DownloadFileChunk:
                {
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "fileId và chunkIndex là bắt buộc.");
                    }

                    DownloadFileChunkPayload? dlPayload = request.Data.Value.Deserialize<DownloadFileChunkPayload>(FrameCodec.JsonOptions);
                    if (dlPayload is null || string.IsNullOrWhiteSpace(dlPayload.FileId) || dlPayload.ChunkIndex < 0)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Thông tin tải chunk không hợp lệ.");
                    }

                    return await HandleDownloadFileChunkAsync(request.ClientRequestId, dlPayload, cancellationToken).ConfigureAwait(false);
                }

                case ProtocolActions.GetPatientPosition:
                {
                    GetPatientPositionPayload posPayload = request.Data?.Deserialize<GetPatientPositionPayload>(FrameCodec.JsonOptions)
                        ?? new GetPatientPositionPayload();
                    if (string.IsNullOrWhiteSpace(posPayload.VisitId) && string.IsNullOrWhiteSpace(posPayload.PatientCode))
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest,
                            "Cần cung cấp visitId hoặc patientCode để tra cứu vị trí hàng đợi.");
                    }

                    PatientPositionResult posResult = await _repository
                        .GetPatientPositionAsync(posPayload, cancellationToken)
                        .ConfigureAwait(false);
                    return new CommandResponse(
                        request.ClientRequestId,
                        Ok: true,
                        Data: JsonSerializer.SerializeToElement(posResult, FrameCodec.JsonOptions));
                }

                case ProtocolActions.OrderParaclinical:
                {
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Thiếu dữ liệu chỉ định cận lâm sàng.");
                    }

                    OrderParaclinicalPayload? orderPayload = request.Data.Value.Deserialize<OrderParaclinicalPayload>(FrameCodec.JsonOptions);
                    if (orderPayload is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Dữ liệu chỉ định không hợp lệ.");
                    }

                    WorkflowResult<VisitTransitionResult> outcome = await _repository
                        .OrderParaclinicalAsync(request.ClientRequestId, orderPayload, cancellationToken)
                        .ConfigureAwait(false);

                    return await FinalizeTransitionResponseAsync(
                        request.ClientRequestId, outcome, extraEventType: null, cancellationToken).ConfigureAwait(false);
                }

                case ProtocolActions.CompleteRoom:
                {
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Thiếu dữ liệu hoàn tất phòng.");
                    }

                    CompleteRoomPayload? completePayload = request.Data.Value.Deserialize<CompleteRoomPayload>(FrameCodec.JsonOptions);
                    if (completePayload is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Dữ liệu hoàn tất phòng không hợp lệ.");
                    }

                    WorkflowResult<VisitTransitionResult> outcome = await _repository
                        .CompleteRoomAsync(request.ClientRequestId, completePayload, cancellationToken)
                        .ConfigureAwait(false);

                    return await FinalizeTransitionResponseAsync(
                        request.ClientRequestId, outcome, extraEventType: null, cancellationToken).ConfigureAwait(false);
                }

                case ProtocolActions.IssuePrescription:
                {
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Thiếu dữ liệu kê toa thuốc.");
                    }

                    IssuePrescriptionPayload? rxPayload = request.Data.Value.Deserialize<IssuePrescriptionPayload>(FrameCodec.JsonOptions);
                    if (rxPayload is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Dữ liệu kê toa không hợp lệ.");
                    }

                    WorkflowResult<VisitTransitionResult> outcome = await _repository
                        .IssuePrescriptionAsync(request.ClientRequestId, rxPayload, cancellationToken)
                        .ConfigureAwait(false);

                    return await FinalizeTransitionResponseAsync(
                        request.ClientRequestId, outcome, extraEventType: ProtocolEvents.PrescriptionIssued, cancellationToken).ConfigureAwait(false);
                }

                case ProtocolActions.DispenseMedicine:
                {
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Thiếu dữ liệu phát thuốc.");
                    }

                    DispenseMedicinePayload? dispensePayload = request.Data.Value.Deserialize<DispenseMedicinePayload>(FrameCodec.JsonOptions);
                    if (dispensePayload is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Dữ liệu phát thuốc không hợp lệ.");
                    }

                    WorkflowResult<VisitTransitionResult> outcome = await _repository
                        .DispenseMedicineAsync(request.ClientRequestId, dispensePayload, cancellationToken)
                        .ConfigureAwait(false);

                    return await FinalizeTransitionResponseAsync(
                        request.ClientRequestId, outcome, extraEventType: ProtocolEvents.MedicineDispensed, cancellationToken).ConfigureAwait(false);
                }

                case ProtocolActions.CreatePendingOrder:
                {
                    if (request.Data is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Thiếu dữ liệu chỉ định treo.");
                    }

                    CreatePendingOrderPayload? poPayload = request.Data.Value.Deserialize<CreatePendingOrderPayload>(FrameCodec.JsonOptions);
                    if (poPayload is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Dữ liệu chỉ định treo không hợp lệ.");
                    }

                    WorkflowResult<PendingOrderResult> outcome = await _repository
                        .CreatePendingOrderIdempotentAsync(request.ClientRequestId, poPayload, cancellationToken)
                        .ConfigureAwait(false);

                    if (!outcome.Ok || outcome.Data is null)
                    {
                        return Error(request.ClientRequestId, outcome.ErrorCode ?? ProtocolErrorCodes.BadRequest,
                            outcome.ErrorMessage ?? "Không thể tạo chỉ định treo.");
                    }

                    return new CommandResponse(
                        request.ClientRequestId,
                        Ok: true,
                        Data: JsonSerializer.SerializeToElement(outcome.Data, FrameCodec.JsonOptions),
                        IsDuplicate: outcome.IsDuplicate);
                }

                case ProtocolActions.GetSessionSummary:
                {
                    SessionSummaryResult summary = await _repository.GetWorkflowSessionSummaryAsync(cancellationToken).ConfigureAwait(false);
                    return new CommandResponse(
                        request.ClientRequestId,
                        Ok: true,
                        Data: JsonSerializer.SerializeToElement(summary, FrameCodec.JsonOptions));
                }

                case ProtocolActions.BroadcastMessage:
                    await BroadcastEventAsync(
                        new ServerEvent(ProtocolEvents.SystemNotice, DateTimeOffset.UtcNow, request.Data),
                        cancellationToken).ConfigureAwait(false);
                    return new CommandResponse(request.ClientRequestId, Ok: true);

                case ProtocolActions.GetFileMetadata:
                    if (request.Data is null || !request.Data.Value.TryGetProperty("fileId", out JsonElement idEl))
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "fileId is required.");
                    }

                    string? fileId = idEl.GetString();
                    if (string.IsNullOrWhiteSpace(fileId))
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "fileId cannot be empty.");
                    }

                    FileUploadResult? meta = await _repository.GetFileMetadataAsync(fileId, cancellationToken).ConfigureAwait(false);
                    if (meta is null)
                    {
                        return Error(request.ClientRequestId, ProtocolErrorCodes.NotFound, $"File metadata '{fileId}' not found.");
                    }

                    return new CommandResponse(
                        request.ClientRequestId,
                        Ok: true,
                        Data: JsonSerializer.SerializeToElement(meta, FrameCodec.JsonOptions));

                default:
                    return Error(request.ClientRequestId, ProtocolErrorCodes.UnknownAction, $"Unknown action: {request.Action}");
            }
        }
        catch (JsonException)
        {
            return Error(request.ClientRequestId, ProtocolErrorCodes.BadRequest, "Invalid JSON payload format.");
        }
        catch (Exception)
        {
            return Error(request.ClientRequestId, ProtocolErrorCodes.InternalError, "Internal server error.");
        }
    }

    private async Task<CommandResponse> FinalizeTransitionResponseAsync(
        string clientRequestId,
        WorkflowResult<VisitTransitionResult> outcome,
        string? extraEventType,
        CancellationToken cancellationToken)
    {
        if (!outcome.Ok || outcome.Data is null)
        {
            return Error(
                clientRequestId,
                outcome.ErrorCode ?? ProtocolErrorCodes.BadRequest,
                outcome.ErrorMessage ?? "Không thể chuyển trạng thái bệnh nhân.");
        }

        JsonElement dataJson = JsonSerializer.SerializeToElement(outcome.Data, FrameCodec.JsonOptions);
        if (!outcome.IsDuplicate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await BroadcastEventAsync(
                new ServerEvent(ProtocolEvents.PatientStatusChanged, now, dataJson),
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(extraEventType))
            {
                await BroadcastEventAsync(
                    new ServerEvent(extraEventType, now, dataJson),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return new CommandResponse(clientRequestId, Ok: true, Data: dataJson, IsDuplicate: outcome.IsDuplicate);
    }

    private async Task<CommandResponse> HandleDownloadFileChunkAsync(
        string clientRequestId,
        DownloadFileChunkPayload payload,
        CancellationToken cancellationToken)
    {
        FileUploadResult? meta = await _repository.GetFileMetadataAsync(payload.FileId.Trim(), cancellationToken).ConfigureAwait(false);
        if (meta is null)
        {
            return Error(clientRequestId, ProtocolErrorCodes.NotFound, $"Không tìm thấy tệp '{payload.FileId}'.");
        }

        string storageRoot = Path.GetFullPath(_options.StorageDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fullPath = Path.GetFullPath(Path.Combine(_options.StorageDirectory, meta.RelativePath));
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(storageRoot, cmp) || !File.Exists(fullPath))
        {
            return Error(clientRequestId, ProtocolErrorCodes.NotFound, $"Tệp lưu trữ cho '{payload.FileId}' không tồn tại trên đĩa Server.");
        }

        int totalChunks = (int)((meta.FileSize + FileChunkPacket.DefaultChunkSize - 1) / FileChunkPacket.DefaultChunkSize);
        if (totalChunks == 0 || payload.ChunkIndex >= totalChunks)
        {
            return Error(clientRequestId, ProtocolErrorCodes.BadRequest, $"chunkIndex={payload.ChunkIndex} vượt quá totalChunks={totalChunks}.");
        }

        long offset = (long)payload.ChunkIndex * FileChunkPacket.DefaultChunkSize;
        int length = (int)Math.Min(FileChunkPacket.DefaultChunkSize, meta.FileSize - offset);
        byte[] buffer = new byte[length];

        await using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024, useAsync: true))
        {
            fs.Position = offset;
            int readTotal = 0;
            while (readTotal < length)
            {
                int read = await fs.ReadAsync(buffer.AsMemory(readTotal, length - readTotal), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                readTotal += read;
            }
        }

        var chunkResult = new DownloadFileChunkResult(
            FileId: meta.FileId,
            FileName: meta.FileName,
            ChunkIndex: payload.ChunkIndex,
            TotalChunks: totalChunks,
            TotalSize: meta.FileSize,
            Sha256: meta.Sha256,
            DataBase64: Convert.ToBase64String(buffer));

        return new CommandResponse(
            clientRequestId,
            Ok: true,
            Data: JsonSerializer.SerializeToElement(chunkResult, FrameCodec.JsonOptions));
    }

    private static ClinicStateResult MapToClinicState(QueueSnapshotResult snapshot)
    {
        static QueueItemDto ToItem(QueueEntryDto e) => new(
            QueueNumber: e.QueueNumber,
            VisitId: e.VisitId,
            PatientCode: e.PatientCode,
            FullName: e.FullName,
            HasAppointment: e.HasAppointment,
            IsReturned: e.Status == PatientStatus.DA_QUAY_LAI_P1,
            Status: e.Status,
            QueuePosition: e.PositionInQueue,
            RoomName: e.RoomName,
            StatusDisplay: e.StatusDisplay,
            RegisteredAtUtc: e.RegisteredAtUtc);

        return new ClinicStateResult(
            AllPatients: snapshot.AllVisits.Select(ToItem).ToList(),
            Room1Queue: snapshot.Room1.WaitingQueue.Select(ToItem).ToList(),
            Room2Queue: snapshot.Room2.WaitingQueue.Select(ToItem).ToList(),
            Room3Queue: snapshot.Room3.WaitingQueue.Select(ToItem).ToList(),
            PharmacyQueue: snapshot.Room4.WaitingQueue.Select(ToItem).ToList(),
            CurrentRoom1Patient: snapshot.Room1.ActivePatients.LastOrDefault() is { } active ? ToItem(active) : null);
    }

    private static PatientHistoryResult MapToPatientHistoryResult(PatientHistorySnapshot history, string? currentVisitId)
    {
        var currentResults = new List<DiagnosticRecordDto>();
        var pastEndoscopies = new List<DiagnosticRecordDto>();
        var pastAudiometries = new List<DiagnosticRecordDto>();

        foreach (EndoscopyResultRecord e in history.EndoscopyResults)
        {
            var dto = new DiagnosticRecordDto(
                VisitId: e.VisitId,
                Category: "Nội soi (P3)",
                FileId: e.FileId,
                FileName: string.IsNullOrWhiteSpace(e.FilePath) ? null : Path.GetFileName(e.FilePath),
                Description: e.Description,
                Sha256: e.Sha256,
                PerformedAtUtc: e.PerformedAtUtc);

            if (!string.IsNullOrWhiteSpace(currentVisitId) &&
                string.Equals(e.VisitId, currentVisitId, StringComparison.OrdinalIgnoreCase))
            {
                currentResults.Add(dto);
            }
            else
            {
                pastEndoscopies.Add(dto);
            }
        }

        foreach (AudiometryResultRecord a in history.AudiometryResults)
        {
            var dto = new DiagnosticRecordDto(
                VisitId: a.VisitId,
                Category: "Đo thính lực (P2)",
                FileId: a.FileId,
                FileName: string.IsNullOrWhiteSpace(a.FilePath) ? null : Path.GetFileName(a.FilePath),
                Description: a.Description,
                Sha256: a.Sha256,
                PerformedAtUtc: a.PerformedAtUtc);

            if (!string.IsNullOrWhiteSpace(currentVisitId) &&
                string.Equals(a.VisitId, currentVisitId, StringComparison.OrdinalIgnoreCase))
            {
                currentResults.Add(dto);
            }
            else
            {
                pastAudiometries.Add(dto);
            }
        }

        var nextOrderByVisit = history.PendingOrders
            .Where(o => o.IsForNextVisit)
            .GroupBy(o => o.VisitId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().TargetRoom, StringComparer.OrdinalIgnoreCase);

        var pastPrescriptions = history.Prescriptions
            .Select(rx => new PrescriptionRecordDto(
                VisitId: rx.VisitId,
                Medications: rx.MedicationsJson,
                NextVisitOrderRoom: nextOrderByVisit.TryGetValue(rx.VisitId, out string? nextRoom) ? nextRoom : null,
                FollowUpDate: rx.FollowUpDate?.ToDateTime(TimeOnly.MinValue),
                CreatedAtUtc: rx.CreatedAtUtc))
            .ToList();

        bool doneAudio = !string.IsNullOrWhiteSpace(currentVisitId) &&
            (history.AudiometryResults.Any(a => string.Equals(a.VisitId, currentVisitId, StringComparison.OrdinalIgnoreCase)) ||
             history.PendingOrders.Any(o =>
                 o.OrderType == ClinicDbConstants.OrderTypeAudiometry &&
                 o.Status != ClinicDbConstants.OrderStatusCancelled &&
                 ((string.Equals(o.VisitId, currentVisitId, StringComparison.OrdinalIgnoreCase) && !o.IsForNextVisit) ||
                  string.Equals(o.CompletedInVisitId, currentVisitId, StringComparison.OrdinalIgnoreCase))));

        bool doneEndo = !string.IsNullOrWhiteSpace(currentVisitId) &&
            (history.EndoscopyResults.Any(e => string.Equals(e.VisitId, currentVisitId, StringComparison.OrdinalIgnoreCase)) ||
             history.PendingOrders.Any(o =>
                 o.OrderType == ClinicDbConstants.OrderTypeEndoscopy &&
                 o.Status != ClinicDbConstants.OrderStatusCancelled &&
                 ((string.Equals(o.VisitId, currentVisitId, StringComparison.OrdinalIgnoreCase) && !o.IsForNextVisit) ||
                  string.Equals(o.CompletedInVisitId, currentVisitId, StringComparison.OrdinalIgnoreCase))));

        return new PatientHistoryResult(
            PatientCode: history.Patient.PatientCode,
            FullName: history.Patient.FullName,
            HasDoneAudiometryInCurrentVisit: doneAudio,
            HasDoneEndoscopyInCurrentVisit: doneEndo,
            CurrentVisitResults: currentResults,
            PastEndoscopies: pastEndoscopies,
            PastAudiometries: pastAudiometries,
            PastPrescriptions: pastPrescriptions);
    }

    private void RemoveAndDisposeClient(string sessionId)
    {
        if (_clients.TryRemove(sessionId, out ClientSession? session))
        {
            session.Dispose();
        }
    }

    private static CommandResponse Error(string requestId, string code, string message) =>
        new(requestId, Ok: false, ErrorCode: code, ErrorMessage: message);

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        _listener = null;

        if (_acceptLoopTask is not null)
        {
            try
            {
                await _acceptLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown cancellation.
            }
        }

        foreach (string id in _clients.Keys.ToList())
        {
            RemoveAndDisposeClient(id);
        }

        _cts.Dispose();
    }

    private sealed class ClientSession(string sessionId, TcpClient client) : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private volatile bool _disposed;

        public string SessionId { get; } = sessionId;
        public NetworkStream Stream { get; } = client.GetStream();

        public Task SendFrameAsync(PacketFrame frame, CancellationToken cancellationToken) =>
            SendRawFrameAsync(FrameCodec.Encode(frame), cancellationToken);

        public async Task SendRawFrameAsync(byte[] encodedFrame, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ClientSession));
            }

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(ClientSession));
                }

                await Stream.WriteAsync(encodedFrame, cancellationToken).ConfigureAwait(false);
                await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                Stream.Dispose();
            }
            catch
            {
                // Ignore stream disposal race.
            }

            try
            {
                client.Dispose();
            }
            catch
            {
                // Ignore socket disposal race.
            }
        }
    }
}

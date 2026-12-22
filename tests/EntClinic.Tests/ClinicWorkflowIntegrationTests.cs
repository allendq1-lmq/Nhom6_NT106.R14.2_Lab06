using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EntClinic.Protocol;
using EntClinic.Server;

namespace EntClinic.Tests;

/// <summary>
/// Full end-to-end TCP integration tests verifying F2 scheduling laws, state machine,
/// clinical routing, crash recovery, pharmacy validation, and session audit (D1, D2, D3, D4, D7).
/// </summary>
public sealed class ClinicWorkflowIntegrationTests : IAsyncLifetime
{
    private string _tempDir = string.Empty;
    private string _dbPath = string.Empty;
    private string _storageDir = string.Empty;
    private SqliteClinicRepository _repository = null!;
    private EntTcpServer _server = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ent_f2_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "clinic_f2.db");
        _storageDir = Path.Combine(_tempDir, "storage");

        await StartServerAsync();
    }

    private async Task StartServerAsync()
    {
        var options = new ServerOptions
        {
            BindAddress = IPAddress.Loopback,
            Port = 0,
            DatabasePath = _dbPath,
            StorageDirectory = _storageDir
        };

        _repository = new SqliteClinicRepository(options.DatabasePath);
        await _repository.InitializeAsync();
        _server = new EntTcpServer(options, _repository);
        await _server.StartAsync();
        _port = _server.BoundPort;
    }

    private async Task StopServerAsync()
    {
        await _server.DisposeAsync();
        _repository.Dispose();
    }

    public async Task DisposeAsync()
    {
        await StopServerAsync();
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Ignore transient Windows file lock cleanup issues.
            }
        }
    }

    [Fact]
    public async Task D1_Round1AndRound2_EndToEndOverTcp_MatchesSpecAndPreventsStarvation()
    {
        using WorkflowClient client = await WorkflowClient.ConnectAsync(_port);

        // Round 1: Interleaved 3 Appointed (H) and 3 Walk-in (V)
        RegisterPatientResult h1 = await client.RegisterAsync("BN-H1", "Nguyen Hen 1", hasAppointment: true);
        RegisterPatientResult v1 = await client.RegisterAsync("BN-V1", "Tran Vang Lai 1", hasAppointment: false);
        RegisterPatientResult h2 = await client.RegisterAsync("BN-H2", "Nguyen Hen 2", hasAppointment: true);
        RegisterPatientResult v2 = await client.RegisterAsync("BN-V2", "Tran Vang Lai 2", hasAppointment: false);
        RegisterPatientResult h3 = await client.RegisterAsync("BN-H3", "Nguyen Hen 3", hasAppointment: true);
        RegisterPatientResult v3 = await client.RegisterAsync("BN-V3", "Tran Vang Lai 3", hasAppointment: false);

        Assert.Equal("H-001", h1.TicketCode);
        Assert.Equal("V-001", v1.TicketCode);
        Assert.Equal("H-002", h2.TicketCode);
        Assert.Equal("V-002", v2.TicketCode);
        Assert.Equal("H-003", h3.TicketCode);
        Assert.Equal("V-003", v3.TicketCode);

        QueueSnapshotResult snapBefore = await client.GetQueueSnapshotAsync();
        Assert.Equal(
            ["BN-H1", "BN-H2", "BN-V1", "BN-H3", "BN-V2", "BN-V3"],
            snapBefore.Room1.WaitingQueue.Select(x => x.PatientCode).ToArray());

        var round1Order = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            CallNextResult called = await client.CallNextAsync(ClinicRooms.Room1);
            Assert.True(called.HasPatient);
            round1Order.Add(called.Patient!.PatientCode);
        }

        Assert.Equal(["BN-H1", "BN-H2", "BN-V1", "BN-H3", "BN-V2", "BN-V3"], round1Order.ToArray());

        // Round 2: 10 consecutive Appointed + 2 Walk-ins waiting
        for (int i = 1; i <= 10; i++)
        {
            await client.RegisterAsync($"R2-H{i}", $"Hen R2 {i}", hasAppointment: true);
        }

        await client.RegisterAsync("R2-V1", "Vang Lai R2 1", hasAppointment: false);
        await client.RegisterAsync("R2-V2", "Vang Lai R2 2", hasAppointment: false);

        var round2Turns = new Dictionary<string, int>();
        for (int turn = 1; turn <= 12; turn++)
        {
            CallNextResult called = await client.CallNextAsync(ClinicRooms.Room1);
            Assert.True(called.HasPatient);
            round2Turns[called.Patient!.PatientCode] = turn;
        }

        Assert.Equal(3, round2Turns["R2-V1"]);
        Assert.Equal(6, round2Turns["R2-V2"]);
    }

    [Fact]
    public async Task D2_Round1AndRound2_ReturningPatientPositionAndNoNewPatientStarvation()
    {
        using WorkflowClient client = await WorkflowClient.ConnectAsync(_port);

        // Round 1: Patient A enters Room 1, ordered to Room 2 (Audiometry)
        RegisterPatientResult regA = await client.RegisterAsync("BN-A", "Le Van A", hasAppointment: true);
        CallNextResult calledA = await client.CallNextAsync(ClinicRooms.Room1);
        Assert.Equal(regA.VisitId, calledA.Patient!.VisitId);

        VisitTransitionResult orderA = await client.OrderParaclinicalAsync(regA.VisitId, ClinicRooms.Room2);
        Assert.Equal(PatientStatus.CHO_PHONG_2, orderA.NewStatus);

        // While A is measuring audiometry, 10 new patients register
        for (int i = 1; i <= 10; i++)
        {
            await client.RegisterAsync($"NEW-{i:D2}", $"Benh Nhan Moi {i}", hasAppointment: i % 2 == 1);
        }

        // A finishes Room 2 -> returns to Room 1
        VisitTransitionResult completeA = await client.CompleteRoomAsync(regA.VisitId, ClinicRooms.Room2, "Thinh luc binh thuong");
        Assert.Equal(PatientStatus.DA_QUAY_LAI_P1, completeA.NewStatus);
        Assert.Equal(1, completeA.PositionInNewQueue);

        PatientPositionResult posA = await client.GetPatientPositionAsync(visitId: regA.VisitId);
        Assert.True(posA.Found);
        Assert.Equal(1, posA.PositionInRoomQueue);
        Assert.Equal(11, posA.TotalWaitingInRoom);
        Assert.Equal(ClinicRooms.Room1, posA.RoomName);

        // Drain Room 1 to set up Round 2 cleanly
        while ((await client.CallNextAsync(ClinicRooms.Room1)).HasPatient)
        {
        }

        // Round 2: 2 new patients wait while returning patients arrive continuously
        RegisterPatientResult m1 = await client.RegisterAsync("M1", "Benh Nhan Moi 1", hasAppointment: true);
        RegisterPatientResult m2 = await client.RegisterAsync("M2", "Benh Nhan Moi 2", hasAppointment: false);

        // Seed 4 patients who return to Room 1 continuously
        var returnIds = new List<string>();
        for (int i = 1; i <= 4; i++)
        {
            // Give each a pending P2 order so they enter P2 directly and complete into DA_QUAY_LAI_P1
            RegisterPatientResult r = await client.RegisterAsync($"RET-{i}", $"Quay Lai {i}", hasAppointment: true, pendingOrderRoom: ClinicRooms.Room2);
            returnIds.Add(r.VisitId);
        }

        var turns = new Dictionary<string, int>();
        for (int turn = 1; turn <= 6; turn++)
        {
            if (turn <= returnIds.Count)
            {
                await client.CompleteRoomAsync(returnIds[turn - 1], ClinicRooms.Room2);
            }

            CallNextResult next = await client.CallNextAsync(ClinicRooms.Room1);
            Assert.True(next.HasPatient);
            turns[next.Patient!.PatientCode] = turn;
        }

        Assert.True(turns["M1"] <= 2, $"M1 called at turn {turns["M1"]}, expected <= 2.");
        Assert.True(turns["M2"] <= 4, $"M2 called at turn {turns["M2"]}, expected <= 4.");
    }

    [Fact]
    public async Task D3_PendingOrderBypassesRoom1_AndDuplicateParaclinicalOrderIsRejectedWithReason()
    {
        using WorkflowClient client = await WorkflowClient.ConnectAsync(_port);

        // Previous visit for Patient B ends with a prescription carrying a follow-up Endoscopy (PHONG_3) order.
        RegisterPatientResult bPrev = await client.RegisterAsync("BN-B", "Tran Thi B", hasAppointment: true);
        await client.CallNextAsync(ClinicRooms.Room1);
        VisitTransitionResult rxPrev = await client.IssuePrescriptionAsync(
            bPrev.VisitId,
            diagnosis: "Viem xoang man",
            medications: "Amoxicillin 500mg",
            followUpOrderRoom: ClinicRooms.Room3,
            followUpDate: "2026-12-29");
        Assert.NotNull(rxPrev.PendingOrderId);
        await client.DispenseMedicineAsync(bPrev.VisitId);

        // Now Patient B registers for follow-up WITHOUT manually passing pendingOrderRoom -> auto-routes to Room 3!
        RegisterPatientResult bNext = await client.RegisterAsync("BN-B", "Tran Thi B", hasAppointment: true);
        Assert.Equal(PatientStatus.CHO_PHONG_3, bNext.Status);
        Assert.Contains("Phòng 3", bNext.RoutingReason);

        // Patient C has NO pending order -> enters Room 1 queue normally.
        RegisterPatientResult cReg = await client.RegisterAsync("BN-C", "Pham Van C", hasAppointment: false);
        Assert.Equal(PatientStatus.CHO_PHONG_1, cReg.Status);

        // B completes Endoscopy at Room 3 -> returns to Room 1 queue (DA_QUAY_LAI_P1)
        VisitTransitionResult bDoneP3 = await client.CompleteRoomAsync(bNext.VisitId, ClinicRooms.Room3, "Hinh anh noi soi xoang");
        Assert.Equal(PatientStatus.DA_QUAY_LAI_P1, bDoneP3.NewStatus);

        // Call B into Room 1 -> try ordering Endoscopy again -> MUST be rejected with DUPLICATE_ORDER!
        CallNextResult bCalled = await client.CallNextAsync(ClinicRooms.Room1);
        Assert.Equal(bNext.VisitId, bCalled.Patient!.VisitId);

        CommandResponse dupEndoRes = await client.SendRawCommandAsync(
            ProtocolActions.OrderParaclinical,
            new OrderParaclinicalPayload(bNext.VisitId, ClinicRooms.Room3));
        Assert.False(dupEndoRes.Ok);
        Assert.Equal(ProtocolErrorCodes.DuplicateOrder, dupEndoRes.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(dupEndoRes.ErrorMessage));

        // Now test Audiometry duplicate rejection as explicitly staged in D3:
        // Order Audiometry for B (allowed, first time in this visit), complete P2, call back to P1, re-order P2 -> REJECTED!
        await client.OrderParaclinicalAsync(bNext.VisitId, ClinicRooms.Room2);
        await client.CompleteRoomAsync(bNext.VisitId, ClinicRooms.Room2);

        // Call next until B is back in Room 1 (C may be called once due to 1:1 fairness)
        CallNextResult call1 = await client.CallNextAsync(ClinicRooms.Room1);
        if (call1.Patient!.VisitId != bNext.VisitId)
        {
            CallNextResult call2 = await client.CallNextAsync(ClinicRooms.Room1);
            Assert.Equal(bNext.VisitId, call2.Patient!.VisitId);
        }

        CommandResponse dupAudioRes = await client.SendRawCommandAsync(
            ProtocolActions.OrderParaclinical,
            new OrderParaclinicalPayload(bNext.VisitId, ClinicRooms.Room2));
        Assert.False(dupAudioRes.Ok);
        Assert.Equal(ProtocolErrorCodes.DuplicateOrder, dupAudioRes.ErrorCode);
        Assert.Contains("đo thính lực", dupAudioRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task D4_HardRestartAcrossAll6States_RestoresExactStatesPositionsAndNextCallOrder()
    {
        QueueSnapshotResult beforeCrash;
        using (WorkflowClient client = await WorkflowClient.ConnectAsync(_port))
        {
            // Populate ~20 patients across all 6 active states:
            // 1) CHO_QUAY_THUOC (3 patients)
            for (int i = 1; i <= 3; i++)
            {
                RegisterPatientResult r = await client.RegisterAsync($"PHARM-{i}", $"Thuoc {i}", hasAppointment: true);
                CallNextResult c = await client.CallNextAsync(ClinicRooms.Room1);
                Assert.Equal(r.VisitId, c.Patient!.VisitId);
                await client.IssuePrescriptionAsync(r.VisitId, "Viem hong", "Paracetamol");
            }

            // 2) CHO_PHONG_2 (3 patients)
            for (int i = 1; i <= 3; i++)
            {
                RegisterPatientResult r = await client.RegisterAsync($"P2-{i}", $"Thinh Luc {i}", hasAppointment: true);
                CallNextResult c = await client.CallNextAsync(ClinicRooms.Room1);
                Assert.Equal(r.VisitId, c.Patient!.VisitId);
                await client.OrderParaclinicalAsync(r.VisitId, ClinicRooms.Room2);
            }

            // 3) CHO_PHONG_3 (3 patients)
            for (int i = 1; i <= 3; i++)
            {
                RegisterPatientResult r = await client.RegisterAsync($"P3-{i}", $"Noi Soi {i}", hasAppointment: false);
                CallNextResult c = await client.CallNextAsync(ClinicRooms.Room1);
                Assert.Equal(r.VisitId, c.Patient!.VisitId);
                await client.OrderParaclinicalAsync(r.VisitId, ClinicRooms.Room3);
            }

            // 4) DA_QUAY_LAI_P1 (3 patients who finished P2/P3)
            for (int i = 1; i <= 3; i++)
            {
                RegisterPatientResult r = await client.RegisterAsync($"RET-{i}", $"Quay Lai {i}", hasAppointment: true, pendingOrderRoom: ClinicRooms.Room2);
                await client.CompleteRoomAsync(r.VisitId, ClinicRooms.Room2);
            }

            // 5) DANG_KHAM_P1 (1 patient currently being examined)
            await client.RegisterAsync("EXAM-1", "Dang Kham 1", hasAppointment: true);
            await client.CallNextAsync(ClinicRooms.Room1);

            // 6) CHO_PHONG_1 (7 new patients mixed H & V)
            for (int i = 1; i <= 7; i++)
            {
                await client.RegisterAsync($"WAIT-{i}", $"Cho P1 {i}", hasAppointment: i % 2 == 1);
            }

            beforeCrash = await client.GetQueueSnapshotAsync();
            Assert.Equal(20, beforeCrash.TotalRegistrations);
            Assert.NotEmpty(beforeCrash.Room1.ActivePatients);
            Assert.Contains(beforeCrash.Room1.WaitingQueue, x => x.Status == PatientStatus.CHO_PHONG_1);
            Assert.Contains(beforeCrash.Room1.WaitingQueue, x => x.Status == PatientStatus.DA_QUAY_LAI_P1);
            Assert.Equal(3, beforeCrash.Room2.WaitingCount);
            Assert.Equal(3, beforeCrash.Room3.WaitingCount);
            Assert.Equal(3, beforeCrash.Room4.WaitingCount);
        }

        // Simulate abrupt server termination and restart on the exact same SQLite database.
        await StopServerAsync();
        await StartServerAsync();

        using WorkflowClient reconnected = await WorkflowClient.ConnectAsync(_port);
        QueueSnapshotResult afterRestart = await reconnected.GetQueueSnapshotAsync();

        Assert.Equal(beforeCrash.TotalRegistrations, afterRestart.TotalRegistrations);
        Assert.Equal(beforeCrash.SchedulerState, afterRestart.SchedulerState);

        Assert.Equal(
            beforeCrash.Room1.WaitingQueue.Select(x => (x.VisitId, x.QueueNumber, x.TicketCode, x.Status, x.PositionInQueue)),
            afterRestart.Room1.WaitingQueue.Select(x => (x.VisitId, x.QueueNumber, x.TicketCode, x.Status, x.PositionInQueue)));

        Assert.Equal(
            beforeCrash.Room1.ActivePatients.Select(x => (x.VisitId, x.Status)),
            afterRestart.Room1.ActivePatients.Select(x => (x.VisitId, x.Status)));

        Assert.Equal(
            beforeCrash.Room2.WaitingQueue.Select(x => (x.VisitId, x.PositionInQueue)),
            afterRestart.Room2.WaitingQueue.Select(x => (x.VisitId, x.PositionInQueue)));

        Assert.Equal(
            beforeCrash.Room3.WaitingQueue.Select(x => (x.VisitId, x.PositionInQueue)),
            afterRestart.Room3.WaitingQueue.Select(x => (x.VisitId, x.PositionInQueue)));

        Assert.Equal(
            beforeCrash.Room4.WaitingQueue.Select(x => (x.VisitId, x.PositionInQueue)),
            afterRestart.Room4.WaitingQueue.Select(x => (x.VisitId, x.PositionInQueue)));

        // Next call after restart must call exact #1 from pre-crash snapshot!
        CallNextResult nextAfterRestart = await reconnected.CallNextAsync(ClinicRooms.Room1);
        Assert.Equal(beforeCrash.Room1.WaitingQueue[0].VisitId, nextAfterRestart.Patient!.VisitId);
    }

    [Fact]
    public async Task D7_PharmacyDispense_RejectsPatientWithoutPrescription_AndSummaryIsConsistent()
    {
        using WorkflowClient client = await WorkflowClient.ConnectAsync(_port);

        // Patient 1 completes full flow with prescription + follow-up order + follow-up date
        RegisterPatientResult p1 = await client.RegisterAsync("BN-P1", "Nguyen Co Toa", hasAppointment: true);
        // Patient 2 remains waiting at Room 1 (NO prescription!)
        RegisterPatientResult p2 = await client.RegisterAsync("BN-P2", "Le Chua Co Toa", hasAppointment: false);

        CallNextResult c1 = await client.CallNextAsync(ClinicRooms.Room1);
        Assert.Equal(p1.VisitId, c1.Patient!.VisitId);

        VisitTransitionResult rx1 = await client.IssuePrescriptionAsync(
            p1.VisitId,
            diagnosis: "Viem tai giua",
            medications: "Augmentin 625mg",
            followUpOrderRoom: ClinicRooms.Room2,
            followUpDate: "2027-01-05");
        Assert.Equal(PatientStatus.CHO_QUAY_THUOC, rx1.NewStatus);
        Assert.Contains("Mời đến lấy thuốc", rx1.Visit.StatusDisplay);

        CallNextResult pharmCall = await client.CallNextAsync(ClinicRooms.Room4);
        Assert.True(pharmCall.HasPatient);
        Assert.Equal(p1.VisitId, pharmCall.Patient!.VisitId);

        VisitTransitionResult dispensed = await client.DispenseMedicineAsync(p1.VisitId);
        Assert.Equal(PatientStatus.HOAN_TAT, dispensed.NewStatus);

        // Attempt dispensing for Patient 2 (still CHO_PHONG_1, no prescription) -> MUST BE REJECTED!
        CommandResponse rejectRes = await client.SendRawCommandAsync(
            ProtocolActions.DispenseMedicine,
            new DispenseMedicinePayload(p2.VisitId));
        Assert.False(rejectRes.Ok);
        Assert.Equal(ProtocolErrorCodes.NoPrescription, rejectRes.ErrorCode);
        Assert.Contains("chưa có toa", rejectRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // End-of-session audit summary
        SessionSummaryResult summary = await client.GetSessionSummaryAsync();
        Assert.True(summary.IsConsistent);
        Assert.Equal(2, summary.TotalRegistrations);
        Assert.Equal(summary.TotalRegistrations, summary.SumOfStatusCounts);
        Assert.Equal(0, summary.InvalidStateCount);
        Assert.Empty(summary.DeadlockedVisitIds);
        Assert.Equal(1, summary.CountsByStatus[nameof(PatientStatus.HOAN_TAT)]);
        Assert.Equal(1, summary.CountsByStatus[nameof(PatientStatus.CHO_PHONG_1)]);
    }

    [Fact]
    public async Task StateMutations_SameClientRequestIdRetried_AreIdempotent()
    {
        using WorkflowClient client = await WorkflowClient.ConnectAsync(_port);

        RegisterPatientResult p1 = await client.RegisterAsync("IDEM-1", "Idem One", hasAppointment: true);
        await client.RegisterAsync("IDEM-2", "Idem Two", hasAppointment: true);

        // Retry CALL_NEXT with same clientRequestId -> must NOT pop the second patient!
        string callReqId = Guid.NewGuid().ToString("N");
        CommandResponse call1 = await client.SendRawCommandAsync(ProtocolActions.CallNext, new CallNextPayload(ClinicRooms.Room1), callReqId);
        CommandResponse call2 = await client.SendRawCommandAsync(ProtocolActions.CallNext, new CallNextPayload(ClinicRooms.Room1), callReqId);

        Assert.True(call1.Ok);
        Assert.False(call1.IsDuplicate);
        Assert.True(call2.Ok);
        Assert.True(call2.IsDuplicate);

        CallNextResult r1 = call1.Data!.Value.Deserialize<CallNextResult>(FrameCodec.JsonOptions)!;
        CallNextResult r2 = call2.Data!.Value.Deserialize<CallNextResult>(FrameCodec.JsonOptions)!;
        Assert.Equal(p1.VisitId, r1.Patient!.VisitId);
        Assert.Equal(r1.Patient.VisitId, r2.Patient!.VisitId);

        QueueSnapshotResult snap = await client.GetQueueSnapshotAsync();
        Assert.Equal(1, snap.Room1.WaitingCount); // IDEM-2 still waiting!
    }

    [Fact]
    public async Task F4ClientContractActions_WorkEndToEndWithF2AndF3()
    {
        using WorkflowClient client = await WorkflowClient.ConnectAsync(_port);

        RegisterPatientResult reg = await client.RegisterAsync("F4-001", "Tran Hoang Gia", hasAppointment: true);
        CallNextResult called = await client.CallNextAsync(ClinicRooms.Room1);
        Assert.Equal(reg.VisitId, called.Patient!.VisitId);

        // GET_CLINIC_STATE returns CurrentRoom1Patient & queues
        CommandResponse stateRes = await client.SendRawCommandAsync(ClinicActions.GetClinicState);
        Assert.True(stateRes.Ok, stateRes.ErrorMessage);
        ClinicStateResult state = stateRes.Data!.Value.Deserialize<ClinicStateResult>(FrameCodec.JsonOptions)!;
        Assert.NotNull(state.CurrentRoom1Patient);
        Assert.Equal(reg.VisitId, state.CurrentRoom1Patient!.VisitId);

        // ORDER_DIAGNOSTIC delegates to F2 + F3
        CommandResponse orderRes = await client.SendRawCommandAsync(
            ClinicActions.OrderDiagnostic,
            new OrderDiagnosticPayload(reg.VisitId, ClinicRooms.Room3, "Noi soi tai mui hong"));
        Assert.True(orderRes.Ok, orderRes.ErrorMessage);

        // Upload a small file & complete Room 3
        byte[] imgBytes = [1, 2, 3, 4, 5, 6, 7, 8];
        string sha = Sha256Helper.ComputeHex(imgBytes);
        string reqId = Guid.NewGuid().ToString("N");
        var meta = new FileUploadResult("file-f4-1", reqId, reg.VisitId, "endo.png", "endoscopy", "endoscopy/file-f4-1_endo.png", imgBytes.Length, sha, DateTimeOffset.UtcNow);
        Directory.CreateDirectory(Path.Combine(_storageDir, "endoscopy"));
        await File.WriteAllBytesAsync(Path.Combine(_storageDir, "endoscopy", "file-f4-1_endo.png"), imgBytes);
        await _repository.SaveFileMetadataAsync(meta);

        await client.CompleteRoomAsync(reg.VisitId, ClinicRooms.Room3, "Viem mui di ung");
        await _repository.SaveEndoscopyResultAsync(reg.VisitId, "F4-001", meta.FileId, meta.RelativePath, sha, "Viem mui di ung");

        // Call back into Room 1 and CREATE_PRESCRIPTION with follow-up order
        await client.CallNextAsync(ClinicRooms.Room1);
        CommandResponse rxRes = await client.SendRawCommandAsync(
            ClinicActions.CreatePrescription,
            new CreatePrescriptionPayload(reg.VisitId, "Paracetamol 500mg", ClinicRooms.Room2, new DateTime(2027, 1, 10)));
        Assert.True(rxRes.Ok, rxRes.ErrorMessage);

        // SEARCH_PATIENTS surfaces pending follow-up order for D3 alert in ReceptionForm
        CommandResponse searchRes = await client.SendRawCommandAsync(ClinicActions.SearchPatients, new SearchPatientsPayload("F4-001"));
        Assert.True(searchRes.Ok, searchRes.ErrorMessage);
        SearchPatientsResult search = searchRes.Data!.Value.Deserialize<SearchPatientsResult>(FrameCodec.JsonOptions)!;
        Assert.Single(search.Patients);
        Assert.Equal(ClinicRooms.Room2, search.Patients[0].PendingOrderRoom);

        // GET_PATIENT_HISTORY returns endoscopy & prescription history
        CommandResponse histRes = await client.SendRawCommandAsync(
            ClinicActions.GetPatientHistory,
            new GetPatientHistoryPayload("F4-001", reg.VisitId));
        Assert.True(histRes.Ok, histRes.ErrorMessage);
        PatientHistoryResult history = histRes.Data!.Value.Deserialize<PatientHistoryResult>(FrameCodec.JsonOptions)!;
        Assert.True(history.HasDoneEndoscopyInCurrentVisit);
        Assert.NotEmpty(history.CurrentVisitResults);
        Assert.Single(history.PastPrescriptions);

        // DOWNLOAD_FILE_CHUNK returns intact file chunk with matching SHA-256
        CommandResponse dlRes = await client.SendRawCommandAsync(
            ClinicActions.DownloadFileChunk,
            new DownloadFileChunkPayload(meta.FileId, 0));
        Assert.True(dlRes.Ok, dlRes.ErrorMessage);
        DownloadFileChunkResult chunk = dlRes.Data!.Value.Deserialize<DownloadFileChunkResult>(FrameCodec.JsonOptions)!;
        Assert.Equal(sha, chunk.Sha256);
        Assert.Equal(imgBytes, Convert.FromBase64String(chunk.DataBase64));
    }

    private sealed class WorkflowClient : IDisposable
    {
        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;

        private WorkflowClient(TcpClient tcp)
        {
            _tcp = tcp;
            _stream = tcp.GetStream();
        }

        public static async Task<WorkflowClient> ConnectAsync(int port)
        {
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            return new WorkflowClient(tcp);
        }

        public async Task<CommandResponse> SendRawCommandAsync(string action, object? payload = null, string? requestId = null)
        {
            string id = requestId ?? Guid.NewGuid().ToString("N");
            JsonElement? data = payload is null ? null : JsonSerializer.SerializeToElement(payload, FrameCodec.JsonOptions);
            var req = new CommandRequest(id, action, "TEST-F2", data);
            await FrameCodec.WriteFrameAsync(_stream, FrameCodec.CreateJsonFrame(MsgType.Command, req));

            while (true)
            {
                PacketFrame? frame = await FrameCodec.ReadFrameAsync(_stream);
                if (frame is null)
                {
                    throw new EndOfStreamException("Server closed connection.");
                }

                if (frame.MsgType == MsgType.Response)
                {
                    CommandResponse res = FrameCodec.DeserializeJson<CommandResponse>(frame);
                    if (res.ClientRequestId == id)
                    {
                        return res;
                    }
                }
            }
        }

        public async Task<RegisterPatientResult> RegisterAsync(string code, string name, bool hasAppointment, string? pendingOrderRoom = null)
        {
            CommandResponse res = await SendRawCommandAsync(
                ProtocolActions.RegisterPatient,
                new RegisterPatientPayload(code, name, hasAppointment, pendingOrderRoom));
            Assert.True(res.Ok, res.ErrorMessage);
            return res.Data!.Value.Deserialize<RegisterPatientResult>(FrameCodec.JsonOptions)!;
        }

        public async Task<CallNextResult> CallNextAsync(string roomName)
        {
            CommandResponse res = await SendRawCommandAsync(ProtocolActions.CallNext, new CallNextPayload(roomName));
            Assert.True(res.Ok, res.ErrorMessage);
            return res.Data!.Value.Deserialize<CallNextResult>(FrameCodec.JsonOptions)!;
        }

        public async Task<VisitTransitionResult> OrderParaclinicalAsync(string visitId, string targetRoom)
        {
            CommandResponse res = await SendRawCommandAsync(
                ProtocolActions.OrderParaclinical,
                new OrderParaclinicalPayload(visitId, targetRoom));
            Assert.True(res.Ok, res.ErrorMessage);
            return res.Data!.Value.Deserialize<VisitTransitionResult>(FrameCodec.JsonOptions)!;
        }

        public async Task<VisitTransitionResult> CompleteRoomAsync(string visitId, string roomName, string? summary = null)
        {
            CommandResponse res = await SendRawCommandAsync(
                ProtocolActions.CompleteRoom,
                new CompleteRoomPayload(visitId, roomName, summary));
            Assert.True(res.Ok, res.ErrorMessage);
            return res.Data!.Value.Deserialize<VisitTransitionResult>(FrameCodec.JsonOptions)!;
        }

        public async Task<VisitTransitionResult> IssuePrescriptionAsync(
            string visitId,
            string diagnosis,
            string medications,
            string? followUpOrderRoom = null,
            string? followUpDate = null)
        {
            CommandResponse res = await SendRawCommandAsync(
                ProtocolActions.IssuePrescription,
                new IssuePrescriptionPayload(visitId, diagnosis, medications, null, followUpOrderRoom, followUpDate));
            Assert.True(res.Ok, res.ErrorMessage);
            return res.Data!.Value.Deserialize<VisitTransitionResult>(FrameCodec.JsonOptions)!;
        }

        public async Task<VisitTransitionResult> DispenseMedicineAsync(string visitId)
        {
            CommandResponse res = await SendRawCommandAsync(
                ProtocolActions.DispenseMedicine,
                new DispenseMedicinePayload(visitId));
            Assert.True(res.Ok, res.ErrorMessage);
            return res.Data!.Value.Deserialize<VisitTransitionResult>(FrameCodec.JsonOptions)!;
        }

        public async Task<QueueSnapshotResult> GetQueueSnapshotAsync()
        {
            CommandResponse res = await SendRawCommandAsync(ProtocolActions.GetQueueSnapshot);
            Assert.True(res.Ok, res.ErrorMessage);
            return res.Data!.Value.Deserialize<QueueSnapshotResult>(FrameCodec.JsonOptions)!;
        }

        public async Task<PatientPositionResult> GetPatientPositionAsync(string? visitId = null, string? patientCode = null)
        {
            CommandResponse res = await SendRawCommandAsync(
                ProtocolActions.GetPatientPosition,
                new GetPatientPositionPayload(visitId, patientCode));
            Assert.True(res.Ok, res.ErrorMessage);
            return res.Data!.Value.Deserialize<PatientPositionResult>(FrameCodec.JsonOptions)!;
        }

        public async Task<SessionSummaryResult> GetSessionSummaryAsync()
        {
            CommandResponse res = await SendRawCommandAsync(ProtocolActions.GetSessionSummary);
            Assert.True(res.Ok, res.ErrorMessage);
            return res.Data!.Value.Deserialize<SessionSummaryResult>(FrameCodec.JsonOptions)!;
        }

        public void Dispose()
        {
            _stream.Dispose();
            _tcp.Dispose();
        }
    }
}

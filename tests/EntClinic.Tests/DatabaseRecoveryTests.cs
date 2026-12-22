using EntClinic.Protocol;
using EntClinic.Server;
using EntClinic.Server.Database;
using Microsoft.Data.Sqlite;

namespace EntClinic.Tests;

public sealed class DatabaseRecoveryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public DatabaseRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ent_f3_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "ent_clinic_f3.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best effort cleanup for Windows SQLite file handles.
            }
        }
    }

    [Fact]
    public async Task InitializeAsync_CreatesAllRequiredTablesAndEnablesWal()
    {
        using var repo = new SqliteClinicRepository(_dbPath);
        await repo.InitializeAsync();

        await using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        await conn.OpenAsync();

        await using SqliteCommand pragmaCmd = conn.CreateCommand();
        pragmaCmd.CommandText = "PRAGMA journal_mode;";
        string? journalMode = Convert.ToString(await pragmaCmd.ExecuteScalarAsync());
        Assert.Equal("wal", journalMode, ignoreCase: true);

        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (SqliteCommand tableCmd = conn.CreateCommand())
        {
            tableCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            await using SqliteDataReader reader = await tableCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        string[] expected =
        [
            "IdempotencyLogs",
            "Registrations",
            "FileMetadata",
            "Patients",
            "Visits",
            "QueueEntries",
            "PendingOrders",
            "Prescriptions",
            "EndoscopyResults",
            "AudiometryResults"
        ];

        foreach (string tableName in expected)
        {
            Assert.Contains(tableName, tables);
        }
    }

    [Fact]
    public async Task CrashRecovery_TwentyPatientsAcrossSixStates_PreservesExactOrderAndStatuses()
    {
        var expectedOrder = new List<(string VisitId, int QueueNumber, string Room, PatientStatus Status, int Priority, double SortOrder, bool IsReturned)>();

        using (var repo = new SqliteClinicRepository(_dbPath))
        {
            await repo.InitializeAsync();

            PatientStatus[] distribution =
            [
                PatientStatus.CHO_PHONG_1, PatientStatus.CHO_PHONG_1, PatientStatus.CHO_PHONG_1, PatientStatus.CHO_PHONG_1,
                PatientStatus.DANG_KHAM_P1,
                PatientStatus.CHO_PHONG_2, PatientStatus.CHO_PHONG_2, PatientStatus.CHO_PHONG_2,
                PatientStatus.CHO_PHONG_3, PatientStatus.CHO_PHONG_3, PatientStatus.CHO_PHONG_3,
                PatientStatus.DA_QUAY_LAI_P1, PatientStatus.DA_QUAY_LAI_P1, PatientStatus.DA_QUAY_LAI_P1, PatientStatus.DA_QUAY_LAI_P1,
                PatientStatus.CHO_QUAY_THUOC, PatientStatus.CHO_QUAY_THUOC, PatientStatus.CHO_QUAY_THUOC, PatientStatus.CHO_QUAY_THUOC, PatientStatus.CHO_QUAY_THUOC
            ];

            for (int i = 0; i < distribution.Length; i++)
            {
                var payload = new RegisterPatientPayload($"BN-{i + 1:D3}", $"Benh nhan {i + 1}", i % 2 == 0);
                (RegisterPatientResult reg, bool isDup) = await repo.RegisterPatientIdempotentAsync($"req-d4-{i}", payload);
                Assert.False(isDup);

                PatientStatus targetStatus = distribution[i];
                string room = ClinicDbConstants.MapStatusToRoom(targetStatus);
                bool isReturned = targetStatus == PatientStatus.DA_QUAY_LAI_P1;
                int priority = targetStatus == PatientStatus.DANG_KHAM_P1 ? -1 : isReturned ? 0 : 1;
                double sortOrder = isReturned ? i * 0.5 : (i + 1) * 10.0;

                bool updated = await repo.UpdateQueuePositionAsync(
                    reg.VisitId, room, targetStatus, priority, sortOrder, isReturned, waitingTurns: i % 3);
                Assert.True(updated);

                expectedOrder.Add((reg.VisitId, reg.QueueNumber, room, targetStatus, priority, sortOrder, isReturned));
            }
        }

        // Simulate full restart after abrupt shutdown by opening a brand new repository instance.
        using (var recoveredRepo = new SqliteClinicRepository(_dbPath))
        {
            await recoveredRepo.InitializeAsync();
            QueueRecoveryReport report = await new QueueRecoveryService(recoveredRepo).RecoverAsync();

            Assert.Equal(20, report.TotalActiveEntries);
            Assert.Equal(0, report.TotalCompletedEntries);
            Assert.Equal(0, report.DuplicateQueueNumberCount);
            Assert.Equal(6, report.ActiveStatusBreakdown.Count);

            var sortedExpected = expectedOrder
                .OrderBy(x => x.Room, StringComparer.Ordinal)
                .ThenBy(x => x.Priority)
                .ThenBy(x => x.SortOrder)
                .ToList();

            Assert.Equal(sortedExpected.Count, report.RecoveredActiveQueue.Count);
            for (int i = 0; i < sortedExpected.Count; i++)
            {
                QueueEntryRecord actual = report.RecoveredActiveQueue[i];
                var exp = sortedExpected[i];
                Assert.Equal(exp.VisitId, actual.VisitId);
                Assert.Equal(exp.QueueNumber, actual.QueueNumber);
                Assert.Equal(exp.Room, actual.RoomName);
                Assert.Equal(exp.Status, actual.Status);
                Assert.Equal(exp.Priority, actual.Priority);
                Assert.Equal(exp.SortOrder, actual.SortOrder);
                Assert.Equal(exp.IsReturned, actual.IsReturned);
            }
        }
    }

    [Fact]
    public async Task DuplicateOrdersAndFollowUpRouting_MatchD3Rules()
    {
        using var repo = new SqliteClinicRepository(_dbPath);
        await repo.InitializeAsync();

        // Visit 1: register patient B without pending order -> enters PHONG_1.
        (RegisterPatientResult visit1, _) = await repo.RegisterPatientIdempotentAsync(
            "req-v1", new RegisterPatientPayload("BN-B", "Tran Van B", true));
        Assert.Equal(PatientStatus.CHO_PHONG_1, visit1.Status);

        // Same-visit audiometry order succeeds once, completes, and second order in SAME visit is rejected with clear code.
        CreateOrderResult audio1 = await repo.CreatePendingOrderAsync(
            visit1.VisitId, "BN-B", ClinicDbConstants.OrderTypeAudiometry, ClinicDbConstants.Room2, isForNextVisit: false, notes: "Lan 1");
        Assert.True(audio1.Succeeded);
        Assert.True(await repo.CompletePendingOrderAsync(audio1.Order!.OrderId, visit1.VisitId));

        CreateOrderResult audioDup = await repo.CreatePendingOrderAsync(
            visit1.VisitId, "BN-B", ClinicDbConstants.OrderTypeAudiometry, ClinicDbConstants.Room2, isForNextVisit: false, notes: "Lan 2");
        Assert.False(audioDup.Succeeded);
        Assert.Equal(ClinicDbConstants.ErrDuplicateOrder, audioDup.ErrorCode);

        // Add follow-up endoscopy order for NEXT visit.
        CreateOrderResult nextVisitOrder = await repo.CreatePendingOrderAsync(
            visit1.VisitId, "BN-B", ClinicDbConstants.OrderTypeEndoscopy, ClinicDbConstants.Room3, isForNextVisit: true, notes: "Tai kham noi soi");
        Assert.True(nextVisitOrder.Succeeded);

        // Visit 2: registering same patient without explicit PendingOrderRoom routes directly to CHO_PHONG_3.
        (RegisterPatientResult visit2, _) = await repo.RegisterPatientIdempotentAsync(
            "req-v2", new RegisterPatientPayload("BN-B", "Tran Van B", true));
        Assert.Equal(PatientStatus.CHO_PHONG_3, visit2.Status);
        Assert.True(visit2.QueueNumber > visit1.QueueNumber);

        // Completing that carried-over order in Visit 2 also blocks a duplicate endoscopy order inside Visit 2.
        Assert.True(await repo.CompletePendingOrderAsync(nextVisitOrder.Order!.OrderId, visit2.VisitId));
        CreateOrderResult endoDup = await repo.CreatePendingOrderAsync(
            visit2.VisitId, "BN-B", ClinicDbConstants.OrderTypeEndoscopy, ClinicDbConstants.Room3, isForNextVisit: false);
        Assert.False(endoDup.Succeeded);
        Assert.Equal(ClinicDbConstants.ErrDuplicateOrder, endoDup.ErrorCode);
    }

    [Fact]
    public async Task PatientHistoryAndPharmacyDispensing_MatchD6AndD7Rules()
    {
        using var repo = new SqliteClinicRepository(_dbPath);
        await repo.InitializeAsync();

        (RegisterPatientResult visit, _) = await repo.RegisterPatientIdempotentAsync(
            "req-h1", new RegisterPatientPayload("BN-C", "Le Thi C", false));

        // D7: Dispensing without a prescription must be rejected cleanly.
        DispenseMedicationResult premature = await repo.MarkPrescriptionDispensedAsync(visit.VisitId);
        Assert.False(premature.Succeeded);
        Assert.Equal(ClinicDbConstants.ErrNoPrescription, premature.ErrorCode);

        // D6: Save uploaded file metadata plus endoscopy & audiometry results linked to visit.
        var endoFile = new FileUploadResult(
            FileId: "file-endo-1",
            RequestId: "up-endo-1",
            VisitId: visit.VisitId,
            FileName: "endo.png",
            FileCategory: "endoscopy",
            RelativePath: "endoscopy/file-endo-1_endo.png",
            FileSize: 2_500_000,
            Sha256: new string('a', 64),
            UploadedAtUtc: DateTimeOffset.UtcNow);
        await repo.SaveFileMetadataAsync(endoFile);

        await repo.SaveEndoscopyResultAsync(visit.VisitId, "BN-C", endoFile.FileId, endoFile.RelativePath, endoFile.Sha256, "Viem hong hat");
        await repo.SaveAudiometryResultAsync(visit.VisitId, "BN-C", null, "audiometry/audio_1.png", new string('b', 64), "Binh thuong");

        // Save prescription with follow-up date -> transitions to CHO_QUAY_THUOC.
        PrescriptionRecord rx = await repo.SavePrescriptionAsync(
            visit.VisitId,
            "BN-C",
            "Viem tai giua nhe",
            "[{\"name\":\"Amoxicillin\",\"qty\":10}]",
            "Uong sau an",
            new DateOnly(2026, 12, 29));
        Assert.False(rx.Dispensed);
        Assert.Equal(PatientStatus.CHO_QUAY_THUOC, (await repo.GetVisitAsync(visit.VisitId))!.Status);

        // Dispense once succeeds and transitions visit to HOAN_TAT; second dispense rejected.
        DispenseMedicationResult dispensed = await repo.MarkPrescriptionDispensedAsync(visit.VisitId);
        Assert.True(dispensed.Succeeded);
        Assert.True(dispensed.Prescription!.Dispensed);
        Assert.Equal(PatientStatus.HOAN_TAT, (await repo.GetVisitAsync(visit.VisitId))!.Status);

        DispenseMedicationResult secondDispense = await repo.MarkPrescriptionDispensedAsync(visit.VisitId);
        Assert.False(secondDispense.Succeeded);
        Assert.Equal(ClinicDbConstants.ErrAlreadyDispensed, secondDispense.ErrorCode);

        // Full multi-visit history snapshot for Room 1 (D6).
        PatientHistorySnapshot? history = await repo.GetPatientHistoryAsync("BN-C");
        Assert.NotNull(history);
        Assert.Single(history.Visits);
        Assert.Single(history.Prescriptions);
        Assert.Single(history.EndoscopyResults);
        Assert.Single(history.AudiometryResults);
        Assert.Equal("Viem hong hat", history.EndoscopyResults[0].Description);
        Assert.Equal(new DateOnly(2026, 12, 29), history.Prescriptions[0].FollowUpDate);

        // End-of-session summary reconciles cleanly (D7).
        SessionSummaryReport summary = await repo.GetSessionSummaryAsync();
        Assert.Equal(1, summary.TotalRegistrations);
        Assert.Equal(1, summary.TotalVisits);
        Assert.Equal(1, summary.TotalQueueEntries);
        Assert.Equal(0, summary.DuplicateQueueNumberCount);
        Assert.Equal(0, summary.InvalidStatusCount);
        Assert.Equal(0, summary.StuckWaitingCount);
        Assert.Equal(0, summary.PrescriptionsWithoutDispenseCount);
    }

    [Fact]
    public async Task InitializeAsync_BackfillsLegacyF1RegistrationsWithoutChangingQueueNumbers()
    {
        // Seed a minimal legacy F1 database containing only Registrations/IdempotencyLogs/FileMetadata.
        await using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            await conn.OpenAsync();
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IdempotencyLogs (
                    client_request_id TEXT PRIMARY KEY,
                    action TEXT NOT NULL,
                    response_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL
                );
                CREATE TABLE Registrations (
                    queue_number INTEGER NOT NULL UNIQUE,
                    visit_id TEXT NOT NULL UNIQUE,
                    patient_code TEXT NOT NULL,
                    full_name TEXT NOT NULL,
                    has_appointment INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    pending_order_room TEXT NULL,
                    registered_at_utc TEXT NOT NULL
                );
                INSERT INTO Registrations VALUES (7, 'V-LEGACY-0007', 'BN-OLD', 'Legacy Patient', 1, 'CHO_PHONG_1', NULL, '2026-12-22T05:00:00.0000000+00:00');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        using var repo = new SqliteClinicRepository(_dbPath);
        await repo.InitializeAsync();

        IReadOnlyList<QueueEntryRecord> recovered = await repo.GetRecoverableEntriesAsync();
        Assert.Single(recovered);
        Assert.Equal(7, recovered[0].QueueNumber);
        Assert.Equal("V-LEGACY-0007", recovered[0].VisitId);
        Assert.Equal("BN-OLD", recovered[0].PatientCode);

        // Next registration continues monotonically after 7 (does not collide).
        (RegisterPatientResult next, _) = await repo.RegisterPatientIdempotentAsync(
            "req-after-legacy", new RegisterPatientPayload("BN-NEW", "New Patient", false));
        Assert.Equal(8, next.QueueNumber);
    }

    [Fact]
    public async Task UniqueConstraints_BlockDuplicateQueueNumberAndRequestId()
    {
        using var repo = new SqliteClinicRepository(_dbPath);
        await repo.InitializeAsync();

        (RegisterPatientResult first, _) = await repo.RegisterPatientIdempotentAsync(
            "req-unique-1", new RegisterPatientPayload("BN-U1", "Unique One", true));

        await using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        await conn.OpenAsync();

        await using (SqliteCommand dupQueue = conn.CreateCommand())
        {
            dupQueue.CommandText = """
                INSERT INTO Visits (visit_id, queue_number, patient_code, has_appointment, status, pending_order_room, registered_at_utc, updated_at_utc)
                VALUES ('V-DUP-QUEUE', $q, 'BN-U1', 1, 'CHO_PHONG_1', NULL, '2026-12-22T05:00:00Z', '2026-12-22T05:00:00Z');
                """;
            dupQueue.Parameters.AddWithValue("$q", first.QueueNumber);
            SqliteException ex = await Assert.ThrowsAsync<SqliteException>(() => dupQueue.ExecuteNonQueryAsync());
            Assert.Equal(19, ex.SqliteErrorCode);
        }

        await using (SqliteCommand dupReq = conn.CreateCommand())
        {
            dupReq.CommandText = """
                INSERT INTO IdempotencyLogs (client_request_id, action, response_json, created_at_utc)
                VALUES ('req-unique-1', 'REGISTER_PATIENT', '{}', '2026-12-22T05:00:00Z');
                """;
            SqliteException ex = await Assert.ThrowsAsync<SqliteException>(() => dupReq.ExecuteNonQueryAsync());
            Assert.Equal(19, ex.SqliteErrorCode);
        }

        Assert.Empty(await repo.CheckDuplicateQueueNumbersAsync());
    }
}

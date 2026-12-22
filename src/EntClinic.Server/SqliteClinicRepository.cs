using System.Data;
using System.Globalization;
using System.Text.Json;
using EntClinic.Protocol;
using EntClinic.Server.Database;
using Microsoft.Data.Sqlite;

namespace EntClinic.Server;

/// <summary>
/// SQLite-backed implementation of <see cref="IClinicRepository"/>.
/// Uses WAL mode, <c>synchronous = FULL</c>, foreign keys, UNIQUE constraints,
/// and serialized immediate write transactions for D4 crash recovery, D5 exactly-once semantics,
/// D6 multi-visit history persistence, and D7 reconciliation.
/// </summary>
public sealed class SqliteClinicRepository : IClinicRepository, IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _disposed;

    public SqliteClinicRepository(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = false
        };
        _connectionString = builder.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand pragma = conn.CreateCommand();
        pragma.CommandText = ClinicSchema.ConnectionPragmasSql;
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            await using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = ClinicSchema.InitializeDatabaseSql;
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await BackfillLegacyRegistrationsAsync(conn, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Ensures rows created by an earlier F1 schema (only <c>Registrations</c>) are safely populated
    /// into <c>Patients</c>, <c>Visits</c>, and <c>QueueEntries</c> without altering queue numbers or order.
    /// </summary>
    private static async Task BackfillLegacyRegistrationsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using var tx = (SqliteTransaction)await conn
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);

        long nextSequence;
        await using (SqliteCommand seqCmd = conn.CreateCommand())
        {
            seqCmd.Transaction = tx;
            seqCmd.CommandText = "SELECT COALESCE(MAX(sequence), 0) + 1 FROM QueueEntries;";
            nextSequence = Convert.ToInt64(await seqCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        var missing = new List<(int QueueNumber, string VisitId, string PatientCode, string FullName, int HasAppointment, string Status, string? PendingRoom, string RegisteredAt)>();
        await using (SqliteCommand readCmd = conn.CreateCommand())
        {
            readCmd.Transaction = tx;
            readCmd.CommandText = """
                SELECT r.queue_number, r.visit_id, r.patient_code, r.full_name,
                       r.has_appointment, r.status, r.pending_order_room, r.registered_at_utc
                FROM Registrations r
                LEFT JOIN Visits v ON v.visit_id = r.visit_id
                WHERE v.visit_id IS NULL
                ORDER BY r.queue_number ASC;
                """;
            await using SqliteDataReader reader = await readCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                missing.Add((
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7)));
            }
        }

        foreach (var row in missing)
        {
            PatientStatus status = Enum.TryParse(row.Status, out PatientStatus parsed)
                ? parsed
                : PatientStatus.CHO_PHONG_1;
            string roomName = ClinicDbConstants.MapStatusToRoom(status);

            await UpsertPatientAsync(conn, tx, row.PatientCode, row.FullName, row.RegisteredAt, cancellationToken).ConfigureAwait(false);

            await using (SqliteCommand visitCmd = conn.CreateCommand())
            {
                visitCmd.Transaction = tx;
                visitCmd.CommandText = """
                    INSERT INTO Visits
                        (visit_id, queue_number, patient_code, has_appointment, status, pending_order_room, registered_at_utc, updated_at_utc, completed_at_utc)
                    VALUES
                        ($visitId, $queueNumber, $patientCode, $hasAppointment, $status, $pendingRoom, $registeredAt, $updatedAt, $completedAt)
                    ON CONFLICT(visit_id) DO NOTHING;
                    """;
                visitCmd.Parameters.AddWithValue("$visitId", row.VisitId);
                visitCmd.Parameters.AddWithValue("$queueNumber", row.QueueNumber);
                visitCmd.Parameters.AddWithValue("$patientCode", row.PatientCode);
                visitCmd.Parameters.AddWithValue("$hasAppointment", row.HasAppointment != 0 ? 1 : 0);
                visitCmd.Parameters.AddWithValue("$status", status.ToString());
                visitCmd.Parameters.AddWithValue("$pendingRoom", (object?)row.PendingRoom ?? DBNull.Value);
                visitCmd.Parameters.AddWithValue("$registeredAt", row.RegisteredAt);
                visitCmd.Parameters.AddWithValue("$updatedAt", row.RegisteredAt);
                visitCmd.Parameters.AddWithValue("$completedAt", status == PatientStatus.HOAN_TAT ? row.RegisteredAt : DBNull.Value);
                await visitCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand queueCmd = conn.CreateCommand())
            {
                queueCmd.Transaction = tx;
                queueCmd.CommandText = """
                    INSERT INTO QueueEntries
                        (entry_id, visit_id, queue_number, patient_code, room_name, status, priority, sort_order, sequence, is_returned, waiting_turns, enqueued_at_utc, updated_at_utc)
                    VALUES
                        ($entryId, $visitId, $queueNumber, $patientCode, $roomName, $status, 0, $sortOrder, $sequence, $isReturned, 0, $enqueuedAt, $updatedAt)
                    ON CONFLICT(visit_id) DO NOTHING;
                    """;
                queueCmd.Parameters.AddWithValue("$entryId", $"QE-{row.VisitId}");
                queueCmd.Parameters.AddWithValue("$visitId", row.VisitId);
                queueCmd.Parameters.AddWithValue("$queueNumber", row.QueueNumber);
                queueCmd.Parameters.AddWithValue("$patientCode", row.PatientCode);
                queueCmd.Parameters.AddWithValue("$roomName", roomName);
                queueCmd.Parameters.AddWithValue("$status", status.ToString());
                queueCmd.Parameters.AddWithValue("$sortOrder", (double)nextSequence);
                queueCmd.Parameters.AddWithValue("$sequence", nextSequence);
                queueCmd.Parameters.AddWithValue("$isReturned", status == PatientStatus.DA_QUAY_LAI_P1 ? 1 : 0);
                queueCmd.Parameters.AddWithValue("$enqueuedAt", row.RegisteredAt);
                queueCmd.Parameters.AddWithValue("$updatedAt", row.RegisteredAt);
                await queueCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            nextSequence++;
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<(RegisterPatientResult Result, bool IsDuplicate)> RegisterPatientIdempotentAsync(
        string clientRequestId,
        RegisterPatientPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        ArgumentNullException.ThrowIfNull(payload);

        string patientCode = payload.PatientCode.Trim();
        string fullName = payload.FullName.Trim();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            // 1. Check idempotency cache inside the atomic transaction.
            await using (SqliteCommand lookupCmd = conn.CreateCommand())
            {
                lookupCmd.Transaction = tx;
                lookupCmd.CommandText = "SELECT response_json FROM IdempotencyLogs WHERE client_request_id = $id LIMIT 1;";
                lookupCmd.Parameters.AddWithValue("$id", clientRequestId);
                object? existingObj = await lookupCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (existingObj is string existingJson)
                {
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    RegisterPatientResult cached = JsonSerializer.Deserialize<RegisterPatientResult>(existingJson, FrameCodec.JsonOptions)
                        ?? throw new InvalidDataException("Cached idempotency payload could not be deserialized.");
                    return (cached, true);
                }
            }

            // 2. Resolve initial routing room (explicit payload first, otherwise D3 follow-up pending order).
            string? effectivePendingRoom = payload.PendingOrderRoom;
            if (string.IsNullOrWhiteSpace(effectivePendingRoom))
            {
                await using SqliteCommand pendingCmd = conn.CreateCommand();
                pendingCmd.Transaction = tx;
                pendingCmd.CommandText = """
                    SELECT target_room
                    FROM PendingOrders
                    WHERE patient_code = $patientCode
                      AND is_for_next_visit = 1
                      AND status = $status
                    ORDER BY created_at_utc ASC
                    LIMIT 1;
                    """;
                pendingCmd.Parameters.AddWithValue("$patientCode", patientCode);
                pendingCmd.Parameters.AddWithValue("$status", ClinicDbConstants.OrderStatusPending);
                object? pendingTarget = await pendingCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (pendingTarget is string roomStr)
                {
                    effectivePendingRoom = roomStr;
                }
            }

            PatientStatus initialStatus = effectivePendingRoom?.Trim().ToUpperInvariant() switch
            {
                "PHONG_2" or "P2" => PatientStatus.CHO_PHONG_2,
                "PHONG_3" or "P3" => PatientStatus.CHO_PHONG_3,
                _ => PatientStatus.CHO_PHONG_1
            };
            string initialRoom = ClinicDbConstants.MapStatusToRoom(initialStatus);

            // 3. Allocate the next unique queue number and durable sequence monotonically.
            int nextQueueNumber;
            await using (SqliteCommand maxQueueCmd = conn.CreateCommand())
            {
                maxQueueCmd.Transaction = tx;
                maxQueueCmd.CommandText = """
                    SELECT MAX(q) + 1 FROM (
                        SELECT COALESCE(MAX(queue_number), 0) AS q FROM Registrations
                        UNION ALL
                        SELECT COALESCE(MAX(queue_number), 0) AS q FROM Visits
                        UNION ALL
                        SELECT COALESCE(MAX(queue_number), 0) AS q FROM QueueEntries
                    );
                    """;
                nextQueueNumber = Convert.ToInt32(await maxQueueCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            }

            long nextSequence;
            await using (SqliteCommand maxSeqCmd = conn.CreateCommand())
            {
                maxSeqCmd.Transaction = tx;
                maxSeqCmd.CommandText = "SELECT COALESCE(MAX(sequence), 0) + 1 FROM QueueEntries;";
                nextSequence = Convert.ToInt64(await maxSeqCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            }

            var now = DateTimeOffset.UtcNow;
            string nowIso = now.ToString("O");
            var result = new RegisterPatientResult(
                QueueNumber: nextQueueNumber,
                VisitId: $"V-{now:yyyyMMdd}-{nextQueueNumber:D4}",
                PatientCode: patientCode,
                FullName: fullName,
                HasAppointment: payload.HasAppointment,
                Status: initialStatus,
                RegisteredAtUtc: now);

            // 4. Upsert Patients, then write Registrations (F1 compat), Visits, QueueEntries, and IdempotencyLogs atomically.
            await UpsertPatientAsync(conn, tx, patientCode, fullName, nowIso, cancellationToken).ConfigureAwait(false);

            await using (SqliteCommand insertReg = conn.CreateCommand())
            {
                insertReg.Transaction = tx;
                insertReg.CommandText = """
                    INSERT INTO Registrations
                        (queue_number, visit_id, patient_code, full_name, has_appointment, status, pending_order_room, registered_at_utc)
                    VALUES
                        ($queueNumber, $visitId, $patientCode, $fullName, $hasAppointment, $status, $pendingOrderRoom, $registeredAtUtc);
                    """;
                insertReg.Parameters.AddWithValue("$queueNumber", result.QueueNumber);
                insertReg.Parameters.AddWithValue("$visitId", result.VisitId);
                insertReg.Parameters.AddWithValue("$patientCode", result.PatientCode);
                insertReg.Parameters.AddWithValue("$fullName", result.FullName);
                insertReg.Parameters.AddWithValue("$hasAppointment", result.HasAppointment ? 1 : 0);
                insertReg.Parameters.AddWithValue("$status", result.Status.ToString());
                insertReg.Parameters.AddWithValue("$pendingOrderRoom", (object?)effectivePendingRoom ?? DBNull.Value);
                insertReg.Parameters.AddWithValue("$registeredAtUtc", nowIso);
                await insertReg.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand insertVisit = conn.CreateCommand())
            {
                insertVisit.Transaction = tx;
                insertVisit.CommandText = """
                    INSERT INTO Visits
                        (visit_id, queue_number, patient_code, has_appointment, status, pending_order_room, registered_at_utc, updated_at_utc, completed_at_utc)
                    VALUES
                        ($visitId, $queueNumber, $patientCode, $hasAppointment, $status, $pendingOrderRoom, $registeredAtUtc, $updatedAtUtc, NULL);
                    """;
                insertVisit.Parameters.AddWithValue("$visitId", result.VisitId);
                insertVisit.Parameters.AddWithValue("$queueNumber", result.QueueNumber);
                insertVisit.Parameters.AddWithValue("$patientCode", result.PatientCode);
                insertVisit.Parameters.AddWithValue("$hasAppointment", result.HasAppointment ? 1 : 0);
                insertVisit.Parameters.AddWithValue("$status", result.Status.ToString());
                insertVisit.Parameters.AddWithValue("$pendingOrderRoom", (object?)effectivePendingRoom ?? DBNull.Value);
                insertVisit.Parameters.AddWithValue("$registeredAtUtc", nowIso);
                insertVisit.Parameters.AddWithValue("$updatedAtUtc", nowIso);
                await insertVisit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand insertQueue = conn.CreateCommand())
            {
                insertQueue.Transaction = tx;
                insertQueue.CommandText = """
                    INSERT INTO QueueEntries
                        (entry_id, visit_id, queue_number, patient_code, room_name, status, priority, sort_order, sequence, is_returned, waiting_turns, enqueued_at_utc, updated_at_utc)
                    VALUES
                        ($entryId, $visitId, $queueNumber, $patientCode, $roomName, $status, 0, $sortOrder, $sequence, 0, 0, $enqueuedAtUtc, $updatedAtUtc);
                    """;
                insertQueue.Parameters.AddWithValue("$entryId", $"QE-{result.VisitId}");
                insertQueue.Parameters.AddWithValue("$visitId", result.VisitId);
                insertQueue.Parameters.AddWithValue("$queueNumber", result.QueueNumber);
                insertQueue.Parameters.AddWithValue("$patientCode", result.PatientCode);
                insertQueue.Parameters.AddWithValue("$roomName", initialRoom);
                insertQueue.Parameters.AddWithValue("$status", result.Status.ToString());
                insertQueue.Parameters.AddWithValue("$sortOrder", (double)nextSequence);
                insertQueue.Parameters.AddWithValue("$sequence", nextSequence);
                insertQueue.Parameters.AddWithValue("$enqueuedAtUtc", nowIso);
                insertQueue.Parameters.AddWithValue("$updatedAtUtc", nowIso);
                await insertQueue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            string responseJson = JsonSerializer.Serialize(result, FrameCodec.JsonOptions);
            await using (SqliteCommand insertIdem = conn.CreateCommand())
            {
                insertIdem.Transaction = tx;
                insertIdem.CommandText = """
                    INSERT INTO IdempotencyLogs (client_request_id, action, response_json, created_at_utc)
                    VALUES ($id, $action, $json, $createdAt);
                    """;
                insertIdem.Parameters.AddWithValue("$id", clientRequestId);
                insertIdem.Parameters.AddWithValue("$action", ProtocolActions.RegisterPatient);
                insertIdem.Parameters.AddWithValue("$json", responseJson);
                insertIdem.Parameters.AddWithValue("$createdAt", nowIso);
                await insertIdem.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return (result, false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<string?> GetIdempotencyResponseJsonAsync(string clientRequestId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT response_json FROM IdempotencyLogs WHERE client_request_id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", clientRequestId);
        object? result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    public async Task SaveFileMetadataAsync(FileUploadResult metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO FileMetadata
                    (file_id, request_id, visit_id, file_name, file_category, relative_path, file_size, sha256, uploaded_at_utc)
                VALUES
                    ($fileId, $requestId, $visitId, $fileName, $fileCategory, $relativePath, $fileSize, $sha256, $uploadedAtUtc)
                ON CONFLICT(request_id) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("$fileId", metadata.FileId);
            cmd.Parameters.AddWithValue("$requestId", metadata.RequestId);
            cmd.Parameters.AddWithValue("$visitId", metadata.VisitId);
            cmd.Parameters.AddWithValue("$fileName", metadata.FileName);
            cmd.Parameters.AddWithValue("$fileCategory", metadata.FileCategory);
            cmd.Parameters.AddWithValue("$relativePath", metadata.RelativePath);
            cmd.Parameters.AddWithValue("$fileSize", metadata.FileSize);
            cmd.Parameters.AddWithValue("$sha256", metadata.Sha256);
            cmd.Parameters.AddWithValue("$uploadedAtUtc", metadata.UploadedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<FileUploadResult?> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT file_id, request_id, visit_id, file_name, file_category, relative_path, file_size, sha256, uploaded_at_utc
            FROM FileMetadata
            WHERE file_id = $fileId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$fileId", fileId);
        return await ReadFileMetadataAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileUploadResult?> GetFileMetadataByRequestIdAsync(string requestId, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT file_id, request_id, visit_id, file_name, file_category, relative_path, file_size, sha256, uploaded_at_utc
            FROM FileMetadata
            WHERE request_id = $requestId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$requestId", requestId);
        return await ReadFileMetadataAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountRegistrationsAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Registrations;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    // ------------------------------------------------------------------
    // F3: Patient, Visit & durable Queue recovery (D4)
    // ------------------------------------------------------------------

    public async Task<PatientRecord?> GetPatientAsync(string patientCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(patientCode);

        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT patient_code, full_name, date_of_birth, phone, created_at_utc, updated_at_utc
            FROM Patients
            WHERE patient_code = $patientCode
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$patientCode", patientCode.Trim());
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadPatient(reader);
    }

    public async Task<VisitRecord?> GetVisitAsync(string visitId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);

        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT v.visit_id, v.queue_number, v.patient_code, p.full_name, v.has_appointment,
                   v.status, v.pending_order_room, v.registered_at_utc, v.updated_at_utc, v.completed_at_utc
            FROM Visits v
            INNER JOIN Patients p ON p.patient_code = v.patient_code
            WHERE v.visit_id = $visitId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$visitId", visitId);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadVisit(reader);
    }

    public async Task<IReadOnlyList<QueueEntryRecord>> GetQueueSnapshotAsync(
        string? roomName = null,
        bool includeCompleted = false,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();

        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(roomName))
        {
            clauses.Add("q.room_name = $roomName");
            cmd.Parameters.AddWithValue("$roomName", roomName.Trim().ToUpperInvariant());
        }

        if (!includeCompleted)
        {
            clauses.Add("q.status != 'HOAN_TAT'");
        }

        string whereSql = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : string.Empty;
        cmd.CommandText = $"""
            SELECT q.entry_id, q.visit_id, q.queue_number, q.patient_code, p.full_name,
                   v.has_appointment, q.room_name, q.status, q.priority, q.sort_order,
                   q.sequence, q.is_returned, q.waiting_turns, q.enqueued_at_utc, q.updated_at_utc
            FROM QueueEntries q
            INNER JOIN Visits v ON v.visit_id = q.visit_id
            INNER JOIN Patients p ON p.patient_code = q.patient_code
            {whereSql}
            ORDER BY q.room_name ASC, q.priority ASC, q.sort_order ASC, q.sequence ASC;
            """;

        var entries = new List<QueueEntryRecord>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadQueueEntry(reader));
        }

        return entries;
    }

    public Task<IReadOnlyList<QueueEntryRecord>> GetRecoverableEntriesAsync(CancellationToken cancellationToken = default) =>
        GetQueueSnapshotAsync(roomName: null, includeCompleted: false, cancellationToken);

    public async Task<bool> UpdateQueuePositionAsync(
        string visitId,
        string roomName,
        PatientStatus status,
        int priority,
        double sortOrder,
        bool isReturned,
        int waitingTurns,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);
        ArgumentException.ThrowIfNullOrWhiteSpace(roomName);
        if (waitingTurns < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(waitingTurns), "Waiting turns cannot be negative.");
        }

        string normalizedRoom = roomName.Trim().ToUpperInvariant();
        string statusText = status.ToString();
        string nowIso = DateTimeOffset.UtcNow.ToString("O");

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            int updatedQueue;
            await using (SqliteCommand queueCmd = conn.CreateCommand())
            {
                queueCmd.Transaction = tx;
                queueCmd.CommandText = """
                    UPDATE QueueEntries
                    SET room_name = $roomName,
                        status = $status,
                        priority = $priority,
                        sort_order = $sortOrder,
                        is_returned = $isReturned,
                        waiting_turns = $waitingTurns,
                        updated_at_utc = $updatedAt
                    WHERE visit_id = $visitId;
                    """;
                queueCmd.Parameters.AddWithValue("$roomName", normalizedRoom);
                queueCmd.Parameters.AddWithValue("$status", statusText);
                queueCmd.Parameters.AddWithValue("$priority", priority);
                queueCmd.Parameters.AddWithValue("$sortOrder", sortOrder);
                queueCmd.Parameters.AddWithValue("$isReturned", isReturned ? 1 : 0);
                queueCmd.Parameters.AddWithValue("$waitingTurns", waitingTurns);
                queueCmd.Parameters.AddWithValue("$updatedAt", nowIso);
                queueCmd.Parameters.AddWithValue("$visitId", visitId);
                updatedQueue = await queueCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (updatedQueue == 0)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            await using (SqliteCommand visitCmd = conn.CreateCommand())
            {
                visitCmd.Transaction = tx;
                visitCmd.CommandText = """
                    UPDATE Visits
                    SET status = $status,
                        updated_at_utc = $updatedAt,
                        completed_at_utc = CASE WHEN $status = 'HOAN_TAT' THEN COALESCE(completed_at_utc, $updatedAt) ELSE completed_at_utc END
                    WHERE visit_id = $visitId;
                    """;
                visitCmd.Parameters.AddWithValue("$status", statusText);
                visitCmd.Parameters.AddWithValue("$updatedAt", nowIso);
                visitCmd.Parameters.AddWithValue("$visitId", visitId);
                await visitCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand regCmd = conn.CreateCommand())
            {
                regCmd.Transaction = tx;
                regCmd.CommandText = "UPDATE Registrations SET status = $status WHERE visit_id = $visitId;";
                regCmd.Parameters.AddWithValue("$status", statusText);
                regCmd.Parameters.AddWithValue("$visitId", visitId);
                await regCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ------------------------------------------------------------------
    // F3: Diagnostic orders & prescriptions (D3, D7)
    // ------------------------------------------------------------------

    public async Task<CreateOrderResult> CreatePendingOrderAsync(
        string visitId,
        string patientCode,
        string orderType,
        string targetRoom,
        bool isForNextVisit = false,
        string? notes = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);
        ArgumentException.ThrowIfNullOrWhiteSpace(patientCode);

        string normalizedType = orderType?.Trim().ToUpperInvariant() ?? string.Empty;
        string normalizedRoom = targetRoom?.Trim().ToUpperInvariant() ?? string.Empty;

        if (normalizedType is not (ClinicDbConstants.OrderTypeAudiometry or ClinicDbConstants.OrderTypeEndoscopy)
            || normalizedRoom is not (ClinicDbConstants.Room2 or ClinicDbConstants.Room3))
        {
            return new CreateOrderResult(
                Succeeded: false,
                ErrorCode: ClinicDbConstants.ErrInvalidOrder,
                ErrorMessage: $"Invalid diagnostic order type '{orderType}' or target room '{targetRoom}'.");
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            // Reject if this visit already had an order of the same type created OR completed (D3).
            if (!isForNextVisit)
            {
                await using SqliteCommand dupCheck = conn.CreateCommand();
                dupCheck.Transaction = tx;
                dupCheck.CommandText = """
                    SELECT status
                    FROM PendingOrders
                    WHERE order_type = $orderType
                      AND status != $cancelled
                      AND ((visit_id = $visitId AND is_for_next_visit = 0) OR completed_in_visit_id = $visitId)
                    LIMIT 1;
                    """;
                dupCheck.Parameters.AddWithValue("$orderType", normalizedType);
                dupCheck.Parameters.AddWithValue("$cancelled", ClinicDbConstants.OrderStatusCancelled);
                dupCheck.Parameters.AddWithValue("$visitId", visitId);
                object? existingStatus = await dupCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (existingStatus is string statusStr)
                {
                    await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new CreateOrderResult(
                        Succeeded: false,
                        ErrorCode: ClinicDbConstants.ErrDuplicateOrder,
                        ErrorMessage: $"Duplicate {normalizedType} order in visit '{visitId}' (existing status: {statusStr}).");
                }
            }

            var now = DateTimeOffset.UtcNow;
            var order = new PendingOrderRecord(
                OrderId: $"ORD-{Guid.NewGuid():N}",
                VisitId: visitId,
                PatientCode: patientCode.Trim(),
                OrderType: normalizedType,
                TargetRoom: normalizedRoom,
                Status: ClinicDbConstants.OrderStatusPending,
                IsForNextVisit: isForNextVisit,
                CompletedInVisitId: null,
                Notes: notes,
                CreatedAtUtc: now,
                CompletedAtUtc: null);

            try
            {
                await using SqliteCommand insertCmd = conn.CreateCommand();
                insertCmd.Transaction = tx;
                insertCmd.CommandText = """
                    INSERT INTO PendingOrders
                        (order_id, visit_id, patient_code, order_type, target_room, status, is_for_next_visit, completed_in_visit_id, notes, created_at_utc, completed_at_utc)
                    VALUES
                        ($orderId, $visitId, $patientCode, $orderType, $targetRoom, $status, $isForNextVisit, NULL, $notes, $createdAtUtc, NULL);
                    """;
                insertCmd.Parameters.AddWithValue("$orderId", order.OrderId);
                insertCmd.Parameters.AddWithValue("$visitId", order.VisitId);
                insertCmd.Parameters.AddWithValue("$patientCode", order.PatientCode);
                insertCmd.Parameters.AddWithValue("$orderType", order.OrderType);
                insertCmd.Parameters.AddWithValue("$targetRoom", order.TargetRoom);
                insertCmd.Parameters.AddWithValue("$status", order.Status);
                insertCmd.Parameters.AddWithValue("$isForNextVisit", order.IsForNextVisit ? 1 : 0);
                insertCmd.Parameters.AddWithValue("$notes", (object?)order.Notes ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue("$createdAtUtc", order.CreatedAtUtc.ToString("O"));
                await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new CreateOrderResult(
                    Succeeded: false,
                    ErrorCode: ClinicDbConstants.ErrDuplicateOrder,
                    ErrorMessage: $"Order rejected by database constraint: {ex.Message}");
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new CreateOrderResult(Succeeded: true, Order: order);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<PendingOrderRecord>> GetPendingOrdersForPatientAsync(
        string patientCode,
        bool onlyPending = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(patientCode);

        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        string statusFilter = onlyPending ? "AND status IN ('PENDING', 'IN_PROGRESS')" : string.Empty;
        cmd.CommandText = $"""
            SELECT order_id, visit_id, patient_code, order_type, target_room, status,
                   is_for_next_visit, completed_in_visit_id, notes, created_at_utc, completed_at_utc
            FROM PendingOrders
            WHERE patient_code = $patientCode
            {statusFilter}
            ORDER BY created_at_utc ASC;
            """;
        cmd.Parameters.AddWithValue("$patientCode", patientCode.Trim());

        var orders = new List<PendingOrderRecord>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            orders.Add(ReadPendingOrder(reader));
        }

        return orders;
    }

    public async Task<IReadOnlyList<PendingOrderRecord>> GetPendingOrdersForVisitAsync(
        string visitId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);

        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT order_id, visit_id, patient_code, order_type, target_room, status,
                   is_for_next_visit, completed_in_visit_id, notes, created_at_utc, completed_at_utc
            FROM PendingOrders
            WHERE visit_id = $visitId OR completed_in_visit_id = $visitId
            ORDER BY created_at_utc ASC;
            """;
        cmd.Parameters.AddWithValue("$visitId", visitId);

        var orders = new List<PendingOrderRecord>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            orders.Add(ReadPendingOrder(reader));
        }

        return orders;
    }

    public async Task<bool> CompletePendingOrderAsync(
        string orderId,
        string completedInVisitId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(completedInVisitId);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE PendingOrders
                SET status = $completedStatus,
                    completed_in_visit_id = $completedInVisitId,
                    completed_at_utc = $completedAtUtc
                WHERE order_id = $orderId
                  AND status IN ('PENDING', 'IN_PROGRESS');
                """;
            cmd.Parameters.AddWithValue("$completedStatus", ClinicDbConstants.OrderStatusCompleted);
            cmd.Parameters.AddWithValue("$completedInVisitId", completedInVisitId);
            cmd.Parameters.AddWithValue("$completedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$orderId", orderId);
            return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<PrescriptionRecord> SavePrescriptionAsync(
        string visitId,
        string patientCode,
        string diagnosis,
        string medicationsJson,
        string? notes = null,
        DateOnly? followUpDate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);
        ArgumentException.ThrowIfNullOrWhiteSpace(patientCode);

        var now = DateTimeOffset.UtcNow;
        string nowIso = now.ToString("O");
        string rxId = $"RX-{Guid.NewGuid():N}";
        string normalizedMeds = string.IsNullOrWhiteSpace(medicationsJson) ? "[]" : medicationsJson;
        string? followUpText = followUpDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            await using (SqliteCommand insertCmd = conn.CreateCommand())
            {
                insertCmd.Transaction = tx;
                insertCmd.CommandText = """
                    INSERT INTO Prescriptions
                        (prescription_id, visit_id, patient_code, diagnosis, medications_json, notes, follow_up_date, dispensed, dispensed_at_utc, created_at_utc)
                    VALUES
                        ($rxId, $visitId, $patientCode, $diagnosis, $medsJson, $notes, $followUpDate, 0, NULL, $createdAtUtc)
                    ON CONFLICT(visit_id) DO UPDATE SET
                        diagnosis = excluded.diagnosis,
                        medications_json = excluded.medications_json,
                        notes = excluded.notes,
                        follow_up_date = excluded.follow_up_date;
                    """;
                insertCmd.Parameters.AddWithValue("$rxId", rxId);
                insertCmd.Parameters.AddWithValue("$visitId", visitId);
                insertCmd.Parameters.AddWithValue("$patientCode", patientCode.Trim());
                insertCmd.Parameters.AddWithValue("$diagnosis", diagnosis ?? string.Empty);
                insertCmd.Parameters.AddWithValue("$medsJson", normalizedMeds);
                insertCmd.Parameters.AddWithValue("$notes", (object?)notes ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue("$followUpDate", (object?)followUpText ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue("$createdAtUtc", nowIso);
                await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Transition visit & queue entry to CHO_QUAY_THUOC if not yet completed.
            string pharmacyStatus = PatientStatus.CHO_QUAY_THUOC.ToString();
            await using (SqliteCommand visitCmd = conn.CreateCommand())
            {
                visitCmd.Transaction = tx;
                visitCmd.CommandText = """
                    UPDATE Visits
                    SET status = $status, updated_at_utc = $updatedAt
                    WHERE visit_id = $visitId AND status != 'HOAN_TAT';
                    """;
                visitCmd.Parameters.AddWithValue("$status", pharmacyStatus);
                visitCmd.Parameters.AddWithValue("$updatedAt", nowIso);
                visitCmd.Parameters.AddWithValue("$visitId", visitId);
                await visitCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand queueCmd = conn.CreateCommand())
            {
                queueCmd.Transaction = tx;
                queueCmd.CommandText = """
                    UPDATE QueueEntries
                    SET room_name = $roomName, status = $status, updated_at_utc = $updatedAt
                    WHERE visit_id = $visitId AND status != 'HOAN_TAT';
                    """;
                queueCmd.Parameters.AddWithValue("$roomName", ClinicDbConstants.Pharmacy);
                queueCmd.Parameters.AddWithValue("$status", pharmacyStatus);
                queueCmd.Parameters.AddWithValue("$updatedAt", nowIso);
                queueCmd.Parameters.AddWithValue("$visitId", visitId);
                await queueCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand regCmd = conn.CreateCommand())
            {
                regCmd.Transaction = tx;
                regCmd.CommandText = """
                    UPDATE Registrations
                    SET status = $status
                    WHERE visit_id = $visitId AND status != 'HOAN_TAT';
                    """;
                regCmd.Parameters.AddWithValue("$status", pharmacyStatus);
                regCmd.Parameters.AddWithValue("$visitId", visitId);
                await regCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            PrescriptionRecord saved = await ReadPrescriptionByVisitCoreAsync(conn, tx, visitId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Prescription for visit '{visitId}' could not be read back after save.");

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return saved;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<PrescriptionRecord?> GetPrescriptionByVisitAsync(string visitId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);

        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadPrescriptionByVisitCoreAsync(conn, tx: null, visitId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DispenseMedicationResult> MarkPrescriptionDispensedAsync(
        string visitId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            // 1. Check visit exists.
            string? currentVisitStatus;
            await using (SqliteCommand visitCheck = conn.CreateCommand())
            {
                visitCheck.Transaction = tx;
                visitCheck.CommandText = "SELECT status FROM Visits WHERE visit_id = $visitId LIMIT 1;";
                visitCheck.Parameters.AddWithValue("$visitId", visitId);
                currentVisitStatus = await visitCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            }

            if (currentVisitStatus is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new DispenseMedicationResult(
                    Succeeded: false,
                    ErrorCode: ClinicDbConstants.ErrVisitNotFound,
                    ErrorMessage: $"Visit '{visitId}' does not exist.");
            }

            // 2. Check prescription exists (D7: reject dispensing to patients without a prescription).
            PrescriptionRecord? rx = await ReadPrescriptionByVisitCoreAsync(conn, tx, visitId, cancellationToken).ConfigureAwait(false);
            if (rx is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new DispenseMedicationResult(
                    Succeeded: false,
                    ErrorCode: ClinicDbConstants.ErrNoPrescription,
                    ErrorMessage: $"Cannot dispense medication for visit '{visitId}' (current status: {currentVisitStatus}) because no prescription exists.");
            }

            if (rx.Dispensed)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new DispenseMedicationResult(
                    Succeeded: false,
                    Prescription: rx,
                    ErrorCode: ClinicDbConstants.ErrAlreadyDispensed,
                    ErrorMessage: $"Prescription '{rx.PrescriptionId}' for visit '{visitId}' was already dispensed.");
            }

            // 3. Mark prescription dispensed and complete visit atomically.
            var now = DateTimeOffset.UtcNow;
            string nowIso = now.ToString("O");
            string doneStatus = PatientStatus.HOAN_TAT.ToString();

            await using (SqliteCommand rxCmd = conn.CreateCommand())
            {
                rxCmd.Transaction = tx;
                rxCmd.CommandText = """
                    UPDATE Prescriptions
                    SET dispensed = 1, dispensed_at_utc = $now
                    WHERE visit_id = $visitId;
                    """;
                rxCmd.Parameters.AddWithValue("$now", nowIso);
                rxCmd.Parameters.AddWithValue("$visitId", visitId);
                await rxCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand visitCmd = conn.CreateCommand())
            {
                visitCmd.Transaction = tx;
                visitCmd.CommandText = """
                    UPDATE Visits
                    SET status = $done, updated_at_utc = $now, completed_at_utc = $now
                    WHERE visit_id = $visitId;
                    """;
                visitCmd.Parameters.AddWithValue("$done", doneStatus);
                visitCmd.Parameters.AddWithValue("$now", nowIso);
                visitCmd.Parameters.AddWithValue("$visitId", visitId);
                await visitCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand queueCmd = conn.CreateCommand())
            {
                queueCmd.Transaction = tx;
                queueCmd.CommandText = """
                    UPDATE QueueEntries
                    SET room_name = $roomName, status = $done, updated_at_utc = $now
                    WHERE visit_id = $visitId;
                    """;
                queueCmd.Parameters.AddWithValue("$roomName", ClinicDbConstants.Pharmacy);
                queueCmd.Parameters.AddWithValue("$done", doneStatus);
                queueCmd.Parameters.AddWithValue("$now", nowIso);
                queueCmd.Parameters.AddWithValue("$visitId", visitId);
                await queueCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand regCmd = conn.CreateCommand())
            {
                regCmd.Transaction = tx;
                regCmd.CommandText = "UPDATE Registrations SET status = $done WHERE visit_id = $visitId;";
                regCmd.Parameters.AddWithValue("$done", doneStatus);
                regCmd.Parameters.AddWithValue("$visitId", visitId);
                await regCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            PrescriptionRecord updatedRx = rx with { Dispensed = true, DispensedAtUtc = now };
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new DispenseMedicationResult(Succeeded: true, Prescription: updatedRx);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ------------------------------------------------------------------
    // F3: Medical results & patient history (D6)
    // ------------------------------------------------------------------

    public async Task<EndoscopyResultRecord> SaveEndoscopyResultAsync(
        string visitId,
        string patientCode,
        string? fileId,
        string filePath,
        string sha256,
        string description,
        DateTimeOffset? performedAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);
        ArgumentException.ThrowIfNullOrWhiteSpace(patientCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);

        var record = new EndoscopyResultRecord(
            ResultId: $"ENDO-{Guid.NewGuid():N}",
            VisitId: visitId,
            PatientCode: patientCode.Trim(),
            FileId: fileId,
            FilePath: filePath,
            Sha256: sha256.Trim().ToLowerInvariant(),
            Description: description ?? string.Empty,
            PerformedAtUtc: performedAtUtc ?? DateTimeOffset.UtcNow);

        await InsertDiagnosticResultAsync("EndoscopyResults", record.ResultId, record.VisitId, record.PatientCode,
            record.FileId, record.FilePath, record.Sha256, record.Description, record.PerformedAtUtc, cancellationToken)
            .ConfigureAwait(false);
        return record;
    }

    public async Task<AudiometryResultRecord> SaveAudiometryResultAsync(
        string visitId,
        string patientCode,
        string? fileId,
        string filePath,
        string sha256,
        string description,
        DateTimeOffset? performedAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visitId);
        ArgumentException.ThrowIfNullOrWhiteSpace(patientCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);

        var record = new AudiometryResultRecord(
            ResultId: $"AUDIO-{Guid.NewGuid():N}",
            VisitId: visitId,
            PatientCode: patientCode.Trim(),
            FileId: fileId,
            FilePath: filePath,
            Sha256: sha256.Trim().ToLowerInvariant(),
            Description: description ?? string.Empty,
            PerformedAtUtc: performedAtUtc ?? DateTimeOffset.UtcNow);

        await InsertDiagnosticResultAsync("AudiometryResults", record.ResultId, record.VisitId, record.PatientCode,
            record.FileId, record.FilePath, record.Sha256, record.Description, record.PerformedAtUtc, cancellationToken)
            .ConfigureAwait(false);
        return record;
    }

    private async Task InsertDiagnosticResultAsync(
        string tableName,
        string resultId,
        string visitId,
        string patientCode,
        string? fileId,
        string filePath,
        string sha256,
        string description,
        DateTimeOffset performedAtUtc,
        CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                INSERT INTO {tableName}
                    (result_id, visit_id, patient_code, file_id, file_path, sha256, description, performed_at_utc)
                VALUES
                    ($resultId, $visitId, $patientCode, $fileId, $filePath, $sha256, $description, $performedAtUtc);
                """;
            cmd.Parameters.AddWithValue("$resultId", resultId);
            cmd.Parameters.AddWithValue("$visitId", visitId);
            cmd.Parameters.AddWithValue("$patientCode", patientCode);
            cmd.Parameters.AddWithValue("$fileId", (object?)fileId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$filePath", filePath);
            cmd.Parameters.AddWithValue("$sha256", sha256);
            cmd.Parameters.AddWithValue("$description", description);
            cmd.Parameters.AddWithValue("$performedAtUtc", performedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<PatientHistorySnapshot?> GetPatientHistoryAsync(
        string patientCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(patientCode);
        string code = patientCode.Trim();

        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        PatientRecord? patient = null;
        await using (SqliteCommand pCmd = conn.CreateCommand())
        {
            pCmd.CommandText = """
                SELECT patient_code, full_name, date_of_birth, phone, created_at_utc, updated_at_utc
                FROM Patients
                WHERE patient_code = $code
                LIMIT 1;
                """;
            pCmd.Parameters.AddWithValue("$code", code);
            await using SqliteDataReader r = await pCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                patient = ReadPatient(r);
            }
        }

        if (patient is null)
        {
            return null;
        }

        var visits = new List<VisitRecord>();
        await using (SqliteCommand vCmd = conn.CreateCommand())
        {
            vCmd.CommandText = """
                SELECT v.visit_id, v.queue_number, v.patient_code, p.full_name, v.has_appointment,
                       v.status, v.pending_order_room, v.registered_at_utc, v.updated_at_utc, v.completed_at_utc
                FROM Visits v
                INNER JOIN Patients p ON p.patient_code = v.patient_code
                WHERE v.patient_code = $code
                ORDER BY v.registered_at_utc DESC, v.queue_number DESC;
                """;
            vCmd.Parameters.AddWithValue("$code", code);
            await using SqliteDataReader r = await vCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                visits.Add(ReadVisit(r));
            }
        }

        var prescriptions = new List<PrescriptionRecord>();
        await using (SqliteCommand rxCmd = conn.CreateCommand())
        {
            rxCmd.CommandText = """
                SELECT prescription_id, visit_id, patient_code, diagnosis, medications_json,
                       notes, follow_up_date, dispensed, dispensed_at_utc, created_at_utc
                FROM Prescriptions
                WHERE patient_code = $code
                ORDER BY created_at_utc DESC;
                """;
            rxCmd.Parameters.AddWithValue("$code", code);
            await using SqliteDataReader r = await rxCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                prescriptions.Add(ReadPrescription(r));
            }
        }

        var endoscopy = new List<EndoscopyResultRecord>();
        await using (SqliteCommand eCmd = conn.CreateCommand())
        {
            eCmd.CommandText = """
                SELECT result_id, visit_id, patient_code, file_id, file_path, sha256, description, performed_at_utc
                FROM EndoscopyResults
                WHERE patient_code = $code
                ORDER BY performed_at_utc DESC;
                """;
            eCmd.Parameters.AddWithValue("$code", code);
            await using SqliteDataReader r = await eCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                endoscopy.Add(new EndoscopyResultRecord(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetString(4),
                    r.GetString(5),
                    r.GetString(6),
                    ParseRoundtrip(r.GetString(7))));
            }
        }

        var audiometry = new List<AudiometryResultRecord>();
        await using (SqliteCommand aCmd = conn.CreateCommand())
        {
            aCmd.CommandText = """
                SELECT result_id, visit_id, patient_code, file_id, file_path, sha256, description, performed_at_utc
                FROM AudiometryResults
                WHERE patient_code = $code
                ORDER BY performed_at_utc DESC;
                """;
            aCmd.Parameters.AddWithValue("$code", code);
            await using SqliteDataReader r = await aCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                audiometry.Add(new AudiometryResultRecord(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetString(4),
                    r.GetString(5),
                    r.GetString(6),
                    ParseRoundtrip(r.GetString(7))));
            }
        }

        var orders = new List<PendingOrderRecord>();
        await using (SqliteCommand oCmd = conn.CreateCommand())
        {
            oCmd.CommandText = """
                SELECT order_id, visit_id, patient_code, order_type, target_room, status,
                       is_for_next_visit, completed_in_visit_id, notes, created_at_utc, completed_at_utc
                FROM PendingOrders
                WHERE patient_code = $code
                ORDER BY created_at_utc DESC;
                """;
            oCmd.Parameters.AddWithValue("$code", code);
            await using SqliteDataReader r = await oCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                orders.Add(ReadPendingOrder(r));
            }
        }

        return new PatientHistorySnapshot(patient, visits, prescriptions, endoscopy, audiometry, orders);
    }

    // ------------------------------------------------------------------
    // F3: D5 & D7 verification / audit queries
    // ------------------------------------------------------------------

    public async Task<IReadOnlyList<DuplicateQueueEntry>> CheckDuplicateQueueNumbersAsync(
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT queue_number, COUNT(*) AS cnt
            FROM Visits
            GROUP BY queue_number
            HAVING COUNT(*) > 1
            ORDER BY queue_number ASC;
            """;

        var duplicates = new List<DuplicateQueueEntry>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            duplicates.Add(new DuplicateQueueEntry(reader.GetInt32(0), reader.GetInt32(1)));
        }

        return duplicates;
    }

    public async Task<SessionSummaryReport> GetSessionSummaryAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        int totalRegistrations = await ExecuteScalarIntAsync(conn, "SELECT COUNT(*) FROM Registrations;", cancellationToken).ConfigureAwait(false);
        int totalVisits = await ExecuteScalarIntAsync(conn, "SELECT COUNT(*) FROM Visits;", cancellationToken).ConfigureAwait(false);
        int totalQueueEntries = await ExecuteScalarIntAsync(conn, "SELECT COUNT(*) FROM QueueEntries;", cancellationToken).ConfigureAwait(false);
        int totalIdempotencyLogs = await ExecuteScalarIntAsync(conn, "SELECT COUNT(*) FROM IdempotencyLogs;", cancellationToken).ConfigureAwait(false);
        int duplicateQueueCount = await ExecuteScalarIntAsync(
            conn,
            "SELECT COUNT(*) FROM (SELECT queue_number FROM Visits GROUP BY queue_number HAVING COUNT(*) > 1);",
            cancellationToken).ConfigureAwait(false);
        int invalidStatusCount = await ExecuteScalarIntAsync(
            conn,
            """
            SELECT COUNT(*) FROM Visits
            WHERE status NOT IN (
                'CHO_PHONG_1', 'DANG_KHAM_P1', 'CHO_PHONG_2', 'CHO_PHONG_3',
                'DA_QUAY_LAI_P1', 'CHO_QUAY_THUOC', 'HOAN_TAT'
            );
            """,
            cancellationToken).ConfigureAwait(false);
        int stuckWaitingCount = await ExecuteScalarIntAsync(
            conn,
            """
            SELECT COUNT(*) FROM Visits v
            LEFT JOIN QueueEntries q ON q.visit_id = v.visit_id
            WHERE v.status != 'HOAN_TAT'
              AND (q.visit_id IS NULL OR q.status != v.status);
            """,
            cancellationToken).ConfigureAwait(false);
        int undispensedRxCount = await ExecuteScalarIntAsync(
            conn,
            "SELECT COUNT(*) FROM Prescriptions WHERE dispensed = 0;",
            cancellationToken).ConfigureAwait(false);

        var breakdown = new List<StatusCountEntry>();
        await using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT status, COUNT(*) AS cnt
                FROM Visits
                GROUP BY status
                ORDER BY status ASC;
                """;
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                breakdown.Add(new StatusCountEntry(reader.GetString(0), reader.GetInt32(1)));
            }
        }

        return new SessionSummaryReport(
            TotalRegistrations: totalRegistrations,
            TotalVisits: totalVisits,
            TotalQueueEntries: totalQueueEntries,
            TotalIdempotencyLogs: totalIdempotencyLogs,
            DuplicateQueueNumberCount: duplicateQueueCount,
            InvalidStatusCount: invalidStatusCount,
            StuckWaitingCount: stuckWaitingCount,
            PrescriptionsWithoutDispenseCount: undispensedRxCount,
            StatusBreakdown: breakdown,
            GeneratedAtUtc: DateTimeOffset.UtcNow);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static async Task UpsertPatientAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string patientCode,
        string fullName,
        string timestampIso,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO Patients (patient_code, full_name, date_of_birth, phone, created_at_utc, updated_at_utc)
            VALUES ($code, $name, NULL, NULL, $ts, $ts)
            ON CONFLICT(patient_code) DO UPDATE SET
                full_name = excluded.full_name,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("$code", patientCode);
        cmd.Parameters.AddWithValue("$name", fullName);
        cmd.Parameters.AddWithValue("$ts", timestampIso);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PrescriptionRecord?> ReadPrescriptionByVisitCoreAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string visitId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT prescription_id, visit_id, patient_code, diagnosis, medications_json,
                   notes, follow_up_date, dispensed, dispensed_at_utc, created_at_utc
            FROM Prescriptions
            WHERE visit_id = $visitId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$visitId", visitId);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadPrescription(reader)
            : null;
    }

    private static async Task<FileUploadResult?> ReadFileMetadataAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new FileUploadResult(
            FileId: reader.GetString(0),
            RequestId: reader.GetString(1),
            VisitId: reader.GetString(2),
            FileName: reader.GetString(3),
            FileCategory: reader.GetString(4),
            RelativePath: reader.GetString(5),
            FileSize: reader.GetInt64(6),
            Sha256: reader.GetString(7),
            UploadedAtUtc: ParseRoundtrip(reader.GetString(8)));
    }

    private static async Task<int> ExecuteScalarIntAsync(
        SqliteConnection conn,
        string sql,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static PatientRecord ReadPatient(SqliteDataReader r) => new(
        PatientCode: r.GetString(0),
        FullName: r.GetString(1),
        DateOfBirth: r.IsDBNull(2) ? null : r.GetString(2),
        Phone: r.IsDBNull(3) ? null : r.GetString(3),
        CreatedAtUtc: ParseRoundtrip(r.GetString(4)),
        UpdatedAtUtc: ParseRoundtrip(r.GetString(5)));

    private static VisitRecord ReadVisit(SqliteDataReader r) => new(
        VisitId: r.GetString(0),
        QueueNumber: r.GetInt32(1),
        PatientCode: r.GetString(2),
        FullName: r.GetString(3),
        HasAppointment: r.GetInt32(4) != 0,
        Status: Enum.Parse<PatientStatus>(r.GetString(5)),
        PendingOrderRoom: r.IsDBNull(6) ? null : r.GetString(6),
        RegisteredAtUtc: ParseRoundtrip(r.GetString(7)),
        UpdatedAtUtc: ParseRoundtrip(r.GetString(8)),
        CompletedAtUtc: r.IsDBNull(9) ? null : ParseRoundtrip(r.GetString(9)));

    private static QueueEntryRecord ReadQueueEntry(SqliteDataReader r) => new(
        EntryId: r.GetString(0),
        VisitId: r.GetString(1),
        QueueNumber: r.GetInt32(2),
        PatientCode: r.GetString(3),
        FullName: r.GetString(4),
        HasAppointment: r.GetInt32(5) != 0,
        RoomName: r.GetString(6),
        Status: Enum.Parse<PatientStatus>(r.GetString(7)),
        Priority: r.GetInt32(8),
        SortOrder: r.GetDouble(9),
        Sequence: r.GetInt64(10),
        IsReturned: r.GetInt32(11) != 0,
        WaitingTurns: r.GetInt32(12),
        EnqueuedAtUtc: ParseRoundtrip(r.GetString(13)),
        UpdatedAtUtc: ParseRoundtrip(r.GetString(14)));

    private static PendingOrderRecord ReadPendingOrder(SqliteDataReader r) => new(
        OrderId: r.GetString(0),
        VisitId: r.GetString(1),
        PatientCode: r.GetString(2),
        OrderType: r.GetString(3),
        TargetRoom: r.GetString(4),
        Status: r.GetString(5),
        IsForNextVisit: r.GetInt32(6) != 0,
        CompletedInVisitId: r.IsDBNull(7) ? null : r.GetString(7),
        Notes: r.IsDBNull(8) ? null : r.GetString(8),
        CreatedAtUtc: ParseRoundtrip(r.GetString(9)),
        CompletedAtUtc: r.IsDBNull(10) ? null : ParseRoundtrip(r.GetString(10)));

    private static PrescriptionRecord ReadPrescription(SqliteDataReader r) => new(
        PrescriptionId: r.GetString(0),
        VisitId: r.GetString(1),
        PatientCode: r.GetString(2),
        Diagnosis: r.GetString(3),
        MedicationsJson: r.GetString(4),
        Notes: r.IsDBNull(5) ? null : r.GetString(5),
        FollowUpDate: r.IsDBNull(6) ? null : DateOnly.ParseExact(r.GetString(6), "yyyy-MM-dd", CultureInfo.InvariantCulture),
        Dispensed: r.GetInt32(7) != 0,
        DispensedAtUtc: r.IsDBNull(8) ? null : ParseRoundtrip(r.GetString(8)),
        CreatedAtUtc: ParseRoundtrip(r.GetString(9)));

    private static DateTimeOffset ParseRoundtrip(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writeLock.Dispose();
    }
}

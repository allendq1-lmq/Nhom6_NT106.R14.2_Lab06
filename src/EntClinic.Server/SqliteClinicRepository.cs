using System.Data;
using System.Globalization;
using System.Text.Json;
using EntClinic.Protocol;
using EntClinic.Server.Database;
using EntClinic.Server.Scheduling;
using Microsoft.Data.Sqlite;

namespace EntClinic.Server;

/// <summary>
/// Unified SQLite-backed implementation of <see cref="IClinicRepository"/> combining:
/// <list type="bullet">
/// <item>F1 core idempotency &amp; file metadata tables</item>
/// <item>F2 deterministic queue scheduler (D1/D2), finite state machine, and clinical routing (D3/D7)</item>
/// <item>F3 normalized clinical schema (<c>Patients</c>, <c>Visits</c>, <c>QueueEntries</c>, <c>PendingOrders</c>,
/// <c>Prescriptions</c>, <c>EndoscopyResults</c>, <c>AudiometryResults</c>) &amp; crash recovery (D4/D5/D6/D7)</item>
/// </list>
/// </summary>
public sealed class SqliteClinicRepository : IClinicRepository, IDisposable
{
    private const string ScheduledVisitSelectColumns = """
        queue_number, visit_id, ticket_code, patient_code, full_name, has_appointment,
        status, queue_entered_seq, pending_order_room, active_pending_order_id,
        has_done_audiometry, has_done_endoscopy, has_prescription,
        follow_up_order_room, follow_up_date, registered_at_utc,
        called_at_utc, completed_at_utc, routing_reason
        """;

    private const string SchedulerStateInitSql = """
        CREATE TABLE IF NOT EXISTS SchedulerState (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            prefer_returned_next INTEGER NOT NULL DEFAULT 1,
            consecutive_appointed_called INTEGER NOT NULL DEFAULT 0,
            next_queue_entered_seq INTEGER NOT NULL DEFAULT 0,
            next_appointed_ticket_seq INTEGER NOT NULL DEFAULT 0,
            next_walkin_ticket_seq INTEGER NOT NULL DEFAULT 0
        );

        INSERT OR IGNORE INTO SchedulerState
            (id, prefer_returned_next, consecutive_appointed_called, next_queue_entered_seq, next_appointed_ticket_seq, next_walkin_ticket_seq)
        VALUES (1, 1, 0, 0, 0, 0);
        """;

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

            await using (SqliteCommand schedCmd = conn.CreateCommand())
            {
                schedCmd.CommandText = SchedulerStateInitSql;
                await schedCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await EnsureRegistrationColumnsMigratedAsync(conn, cancellationToken).ConfigureAwait(false);
            await BackfillLegacyRegistrationsAsync(conn, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task EnsureRegistrationColumnsMigratedAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (SqliteCommand infoCmd = conn.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(Registrations);";
            await using SqliteDataReader reader = await infoCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        (string Column, string Definition)[] requiredColumns =
        [
            ("ticket_code", "TEXT NOT NULL DEFAULT ''"),
            ("queue_entered_seq", "INTEGER NOT NULL DEFAULT 0"),
            ("active_pending_order_id", "TEXT NULL"),
            ("has_done_audiometry", "INTEGER NOT NULL DEFAULT 0"),
            ("has_done_endoscopy", "INTEGER NOT NULL DEFAULT 0"),
            ("has_prescription", "INTEGER NOT NULL DEFAULT 0"),
            ("follow_up_order_room", "TEXT NULL"),
            ("follow_up_date", "TEXT NULL"),
            ("called_at_utc", "TEXT NULL"),
            ("completed_at_utc", "TEXT NULL"),
            ("routing_reason", "TEXT NULL")
        ];

        foreach ((string col, string def) in requiredColumns)
        {
            if (!existingColumns.Contains(col))
            {
                await using SqliteCommand alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE Registrations ADD COLUMN {col} {def};";
                await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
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

            await using (SqliteCommand syncReg = conn.CreateCommand())
            {
                syncReg.Transaction = tx;
                syncReg.CommandText = """
                    UPDATE Registrations
                    SET queue_entered_seq = CASE WHEN queue_entered_seq = 0 THEN $seq ELSE queue_entered_seq END
                    WHERE visit_id = $visitId;
                    """;
                syncReg.Parameters.AddWithValue("$seq", nextSequence);
                syncReg.Parameters.AddWithValue("$visitId", row.VisitId);
                await syncReg.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            nextSequence++;
        }

        await using (SqliteCommand syncSched = conn.CreateCommand())
        {
            syncSched.Transaction = tx;
            syncSched.CommandText = """
                UPDATE SchedulerState
                SET next_queue_entered_seq = MAX(
                    next_queue_entered_seq,
                    COALESCE((SELECT MAX(sequence) FROM QueueEntries), 0),
                    COALESCE((SELECT MAX(queue_entered_seq) FROM Registrations), 0))
                WHERE id = 1;
                """;
            await syncSched.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------
    // F1 + F2 + F3 unified atomic registration (D1, D3, D4, D5)
    // ------------------------------------------------------------------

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

            // 1. Check idempotency cache inside the atomic transaction (D5).
            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                RegisterPatientResult cached = JsonSerializer.Deserialize<RegisterPatientResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached idempotency payload could not be deserialized.");
                return (cached, true);
            }

            // 2. Resolve initial routing room (explicit payload first, otherwise D3 follow-up pending order).
            string? effectivePendingRoom = payload.PendingOrderRoom;
            string? activePendingOrderId = null;
            bool fromPreviousVisitOrder = false;

            if (string.IsNullOrWhiteSpace(effectivePendingRoom))
            {
                (string? orderId, string? targetRoom) = await FindOldestPendingFollowUpOrderAsync(conn, tx, patientCode, cancellationToken)
                    .ConfigureAwait(false);
                if (orderId is not null && targetRoom is not null)
                {
                    activePendingOrderId = orderId;
                    effectivePendingRoom = targetRoom;
                    fromPreviousVisitOrder = true;
                }
            }

            (PatientStatus initialStatus, string? canonicalPendingRoom, string routingReason) =
                PatientStateMachine.DetermineInitialRouting(effectivePendingRoom, fromPreviousVisitOrder);
            string initialRoom = ClinicDbConstants.MapStatusToRoom(initialStatus);

            // 3. Allocate unique queue number, durable sequence, and typed ticket code (H-xxx / V-xxx).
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

            (long nextSequence, int ticketSeq) = await AllocateRegistrationSequencesAsync(
                conn, tx, payload.HasAppointment, cancellationToken).ConfigureAwait(false);
            string ticketCode = QueueSchedulerRules.FormatTicketCode(payload.HasAppointment, ticketSeq);

            var now = DateTimeOffset.UtcNow;
            string nowIso = now.ToString("O");
            string visitId = $"V-{now:yyyyMMdd}-{nextQueueNumber:D4}";

            // 4. Upsert Patients, then write Registrations (F1+F2), Visits (F3), QueueEntries (F3) atomically.
            await UpsertPatientAsync(conn, tx, patientCode, fullName, nowIso, cancellationToken).ConfigureAwait(false);

            await using (SqliteCommand insertReg = conn.CreateCommand())
            {
                insertReg.Transaction = tx;
                insertReg.CommandText = """
                    INSERT INTO Registrations (
                        queue_number, visit_id, ticket_code, patient_code, full_name, has_appointment,
                        status, queue_entered_seq, pending_order_room, active_pending_order_id,
                        has_done_audiometry, has_done_endoscopy, has_prescription,
                        registered_at_utc, routing_reason
                    )
                    VALUES (
                        $queueNumber, $visitId, $ticketCode, $patientCode, $fullName, $hasAppointment,
                        $status, $queueEnteredSeq, $pendingOrderRoom, $activePendingOrderId,
                        0, 0, 0,
                        $registeredAtUtc, $routingReason
                    );
                    """;
                insertReg.Parameters.AddWithValue("$queueNumber", nextQueueNumber);
                insertReg.Parameters.AddWithValue("$visitId", visitId);
                insertReg.Parameters.AddWithValue("$ticketCode", ticketCode);
                insertReg.Parameters.AddWithValue("$patientCode", patientCode);
                insertReg.Parameters.AddWithValue("$fullName", fullName);
                insertReg.Parameters.AddWithValue("$hasAppointment", payload.HasAppointment ? 1 : 0);
                insertReg.Parameters.AddWithValue("$status", initialStatus.ToString());
                insertReg.Parameters.AddWithValue("$queueEnteredSeq", nextSequence);
                insertReg.Parameters.AddWithValue("$pendingOrderRoom", (object?)canonicalPendingRoom ?? DBNull.Value);
                insertReg.Parameters.AddWithValue("$activePendingOrderId", (object?)activePendingOrderId ?? DBNull.Value);
                insertReg.Parameters.AddWithValue("$registeredAtUtc", nowIso);
                insertReg.Parameters.AddWithValue("$routingReason", routingReason);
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
                insertVisit.Parameters.AddWithValue("$visitId", visitId);
                insertVisit.Parameters.AddWithValue("$queueNumber", nextQueueNumber);
                insertVisit.Parameters.AddWithValue("$patientCode", patientCode);
                insertVisit.Parameters.AddWithValue("$hasAppointment", payload.HasAppointment ? 1 : 0);
                insertVisit.Parameters.AddWithValue("$status", initialStatus.ToString());
                insertVisit.Parameters.AddWithValue("$pendingOrderRoom", (object?)canonicalPendingRoom ?? DBNull.Value);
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
                insertQueue.Parameters.AddWithValue("$entryId", $"QE-{visitId}");
                insertQueue.Parameters.AddWithValue("$visitId", visitId);
                insertQueue.Parameters.AddWithValue("$queueNumber", nextQueueNumber);
                insertQueue.Parameters.AddWithValue("$patientCode", patientCode);
                insertQueue.Parameters.AddWithValue("$roomName", initialRoom);
                insertQueue.Parameters.AddWithValue("$status", initialStatus.ToString());
                insertQueue.Parameters.AddWithValue("$sortOrder", (double)nextSequence);
                insertQueue.Parameters.AddWithValue("$sequence", nextSequence);
                insertQueue.Parameters.AddWithValue("$enqueuedAtUtc", nowIso);
                insertQueue.Parameters.AddWithValue("$updatedAtUtc", nowIso);
                await insertQueue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (activePendingOrderId is not null)
            {
                await using SqliteCommand markOrder = conn.CreateCommand();
                markOrder.Transaction = tx;
                markOrder.CommandText = """
                    UPDATE PendingOrders
                    SET status = $inProgress, completed_in_visit_id = $visitId
                    WHERE order_id = $orderId;
                    """;
                markOrder.Parameters.AddWithValue("$inProgress", ClinicDbConstants.OrderStatusInProgress);
                markOrder.Parameters.AddWithValue("$visitId", visitId);
                markOrder.Parameters.AddWithValue("$orderId", activePendingOrderId);
                await markOrder.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // 5. Compute exact 1-based F2 position in the destination room queue.
            int positionInQueue = await ComputeVisitPositionInQueueAsync(conn, tx, visitId, initialStatus, cancellationToken)
                .ConfigureAwait(false);

            var result = new RegisterPatientResult(
                QueueNumber: nextQueueNumber,
                VisitId: visitId,
                PatientCode: patientCode,
                FullName: fullName,
                HasAppointment: payload.HasAppointment,
                Status: initialStatus,
                RegisteredAtUtc: now,
                TicketCode: ticketCode,
                PositionInQueue: positionInQueue,
                RoutingReason: routingReason);

            await SaveIdempotencyAsync(
                conn, tx, clientRequestId, ProtocolActions.RegisterPatient, result, now, cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return (result, false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ------------------------------------------------------------------
    // F2 Queue Scheduling, State Machine & Clinical Routing Operations
    // ------------------------------------------------------------------

    public async Task<WorkflowResult<CallNextResult>> CallNextAsync(
        string clientRequestId,
        string roomName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);

        string? canonicalRoom = ClinicRooms.Normalize(roomName);
        if (canonicalRoom is null)
        {
            return WorkflowResult<CallNextResult>.Failure(
                ProtocolErrorCodes.InvalidRoom,
                $"Tên phòng không hợp lệ: '{roomName}'. Hỗ trợ PHONG_1, PHONG_2, PHONG_3, PHONG_4.");
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                CallNextResult cached = JsonSerializer.Deserialize<CallNextResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached CALL_NEXT payload could not be deserialized.");
                return WorkflowResult<CallNextResult>.Success(cached, isDuplicate: true);
            }

            SchedulerCursor cursor = await ReadSchedulerCursorAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            string nowIso = now.ToString("O");

            if (canonicalRoom == ClinicRooms.Room1)
            {
                List<ScheduledVisit> waitingRoom1 = await ReadScheduledVisitsByStatusesAsync(
                    conn, tx, [PatientStatus.CHO_PHONG_1, PatientStatus.DA_QUAY_LAI_P1], cancellationToken).ConfigureAwait(false);

                Room1SelectionResult selection = QueueSchedulerRules.SelectNextForRoom1(waitingRoom1, cursor);
                if (selection.Selected is null)
                {
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    var emptyResult = new CallNextResult(
                        RoomName: ClinicRooms.Room1,
                        HasPatient: false,
                        Patient: null,
                        RemainingInRoom: 0,
                        SchedulerState: cursor.ToDto(),
                        CalledAtUtc: now,
                        SelectionReason: selection.SelectionReason,
                        Note: "Hàng chờ Phòng 1 hiện đang trống.");
                    return WorkflowResult<CallNextResult>.Success(emptyResult);
                }

                StateTransitionDecision decision = PatientStateMachine.ValidateCallIntoRoom1(selection.Selected);
                if (!decision.Allowed)
                {
                    await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return WorkflowResult<CallNextResult>.Failure(decision.ErrorCode!, decision.Reason);
                }

                string examStatus = PatientStatus.DANG_KHAM_P1.ToString();
                await using (SqliteCommand updateReg = conn.CreateCommand())
                {
                    updateReg.Transaction = tx;
                    updateReg.CommandText = """
                        UPDATE Registrations
                        SET status = $status, called_at_utc = $calledAt
                        WHERE visit_id = $visitId;
                        """;
                    updateReg.Parameters.AddWithValue("$status", examStatus);
                    updateReg.Parameters.AddWithValue("$calledAt", nowIso);
                    updateReg.Parameters.AddWithValue("$visitId", selection.Selected.VisitId);
                    await updateReg.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await SyncNormalizedStatusAsync(
                    conn, tx, selection.Selected.VisitId, ClinicRooms.Room1, PatientStatus.DANG_KHAM_P1,
                    priority: -1, sortOrder: null, isReturned: selection.Selected.Status == PatientStatus.DA_QUAY_LAI_P1,
                    nowIso, completedAtIso: null, cancellationToken).ConfigureAwait(false);

                await UpdateSchedulerCursorAsync(conn, tx, selection.NextCursor, cancellationToken).ConfigureAwait(false);

                ScheduledVisit updatedRecord = selection.Selected with
                {
                    Status = PatientStatus.DANG_KHAM_P1,
                    CalledAtUtc = now
                };

                var callResult = new CallNextResult(
                    RoomName: ClinicRooms.Room1,
                    HasPatient: true,
                    Patient: updatedRecord.ToDto(positionInQueue: 0, lane: selection.Lane),
                    RemainingInRoom: waitingRoom1.Count - 1,
                    SchedulerState: selection.NextCursor.ToDto(),
                    CalledAtUtc: now,
                    SelectionReason: selection.SelectionReason,
                    Note: decision.Reason);

                await SaveIdempotencyAsync(
                    conn, tx, clientRequestId, ProtocolActions.CallNext, callResult, now, cancellationToken).ConfigureAwait(false);

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<CallNextResult>.Success(callResult);
            }
            else
            {
                PatientStatus roomStatus = canonicalRoom switch
                {
                    ClinicRooms.Room2 => PatientStatus.CHO_PHONG_2,
                    ClinicRooms.Room3 => PatientStatus.CHO_PHONG_3,
                    _ => PatientStatus.CHO_QUAY_THUOC
                };

                List<ScheduledVisit> waiting = await ReadScheduledVisitsByStatusesAsync(conn, tx, [roomStatus], cancellationToken)
                    .ConfigureAwait(false);

                ScheduledVisit? selected = QueueSchedulerRules.SelectNextFifo(waiting);
                if (selected is null)
                {
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    var emptyResult = new CallNextResult(
                        RoomName: canonicalRoom,
                        HasPatient: false,
                        Patient: null,
                        RemainingInRoom: 0,
                        SchedulerState: cursor.ToDto(),
                        CalledAtUtc: now,
                        SelectionReason: $"Không có bệnh nhân đang chờ tại {ClinicRooms.GetDisplayName(canonicalRoom)}.",
                        Note: $"Hàng chờ {ClinicRooms.GetDisplayName(canonicalRoom)} hiện đang trống.");
                    return WorkflowResult<CallNextResult>.Success(emptyResult);
                }

                await using (SqliteCommand markCalled = conn.CreateCommand())
                {
                    markCalled.Transaction = tx;
                    markCalled.CommandText = """
                        UPDATE Registrations
                        SET called_at_utc = $calledAt
                        WHERE visit_id = $visitId;
                        """;
                    markCalled.Parameters.AddWithValue("$calledAt", nowIso);
                    markCalled.Parameters.AddWithValue("$visitId", selected.VisitId);
                    await markCalled.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                IReadOnlyList<ProjectedQueueItem> projected = QueueSchedulerRules.ProjectFifoQueue(waiting, canonicalRoom);
                int pos = projected.FirstOrDefault(x => x.Visit.VisitId == selected.VisitId)?.PositionInQueue ?? 1;

                ScheduledVisit updated = selected with { CalledAtUtc = now };
                int remainingUncalled = waiting.Count(v => v.VisitId != selected.VisitId && v.CalledAtUtc is null);

                var callResult = new CallNextResult(
                    RoomName: canonicalRoom,
                    HasPatient: true,
                    Patient: updated.ToDto(positionInQueue: pos, lane: QueueLanes.Fifo),
                    RemainingInRoom: remainingUncalled,
                    SchedulerState: cursor.ToDto(),
                    CalledAtUtc: now,
                    SelectionReason: $"Hàng đợi FIFO tại {ClinicRooms.GetDisplayName(canonicalRoom)}.",
                    Note: $"Mời bệnh nhân {updated.FullName} ({updated.TicketCode}) vào {ClinicRooms.GetDisplayName(canonicalRoom)}.");

                await SaveIdempotencyAsync(
                    conn, tx, clientRequestId, ProtocolActions.CallNext, callResult, now, cancellationToken).ConfigureAwait(false);

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<CallNextResult>.Success(callResult);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkflowResult<VisitTransitionResult>> OrderParaclinicalAsync(
        string clientRequestId,
        OrderParaclinicalPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        ArgumentNullException.ThrowIfNull(payload);

        if (string.IsNullOrWhiteSpace(payload.VisitId))
        {
            return WorkflowResult<VisitTransitionResult>.Failure(ProtocolErrorCodes.BadRequest, "visitId là bắt buộc.");
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                VisitTransitionResult cached = JsonSerializer.Deserialize<VisitTransitionResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached ORDER_PARACLINICAL payload could not be deserialized.");
                return WorkflowResult<VisitTransitionResult>.Success(cached, isDuplicate: true);
            }

            ScheduledVisit? visit = await ReadScheduledVisitByIdAsync(conn, tx, payload.VisitId.Trim(), cancellationToken)
                .ConfigureAwait(false);
            if (visit is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(
                    ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám '{payload.VisitId}'.");
            }

            // Cross-check F3 PendingOrders table as well so orders completed via F3 APIs also block duplicates (D3).
            bool hasAudioInOrders = await HasSameVisitOrderAsync(conn, tx, visit.VisitId, ClinicDbConstants.OrderTypeAudiometry, cancellationToken)
                .ConfigureAwait(false);
            bool hasEndoInOrders = await HasSameVisitOrderAsync(conn, tx, visit.VisitId, ClinicDbConstants.OrderTypeEndoscopy, cancellationToken)
                .ConfigureAwait(false);
            ScheduledVisit enrichedVisit = visit with
            {
                HasDoneAudiometry = visit.HasDoneAudiometry || hasAudioInOrders,
                HasDoneEndoscopy = visit.HasDoneEndoscopy || hasEndoInOrders
            };

            StateTransitionDecision decision = PatientStateMachine.ValidateOrderParaclinical(enrichedVisit, payload.TargetRoom);
            if (!decision.Allowed)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(decision.ErrorCode!, decision.Reason);
            }

            PatientStatus targetStatus = decision.TargetStatus!.Value;
            string canonicalRoom = ClinicRooms.Normalize(payload.TargetRoom)!;
            string orderType = canonicalRoom == ClinicRooms.Room2
                ? ClinicDbConstants.OrderTypeAudiometry
                : ClinicDbConstants.OrderTypeEndoscopy;

            long nextSeq = await AllocateQueueEnteredSeqAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            string nowIso = now.ToString("O");
            string orderId = $"ORD-{Guid.NewGuid():N}";

            await using (SqliteCommand insertOrder = conn.CreateCommand())
            {
                insertOrder.Transaction = tx;
                insertOrder.CommandText = """
                    INSERT INTO PendingOrders
                        (order_id, visit_id, patient_code, order_type, target_room, status, is_for_next_visit, completed_in_visit_id, notes, created_at_utc, completed_at_utc)
                    VALUES
                        ($orderId, $visitId, $patientCode, $orderType, $targetRoom, $status, 0, NULL, $notes, $now, NULL);
                    """;
                insertOrder.Parameters.AddWithValue("$orderId", orderId);
                insertOrder.Parameters.AddWithValue("$visitId", visit.VisitId);
                insertOrder.Parameters.AddWithValue("$patientCode", visit.PatientCode);
                insertOrder.Parameters.AddWithValue("$orderType", orderType);
                insertOrder.Parameters.AddWithValue("$targetRoom", canonicalRoom);
                insertOrder.Parameters.AddWithValue("$status", ClinicDbConstants.OrderStatusPending);
                insertOrder.Parameters.AddWithValue("$notes", (object?)payload.Notes ?? DBNull.Value);
                insertOrder.Parameters.AddWithValue("$now", nowIso);
                await insertOrder.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE Registrations
                    SET status = $status, queue_entered_seq = $seq, called_at_utc = NULL
                    WHERE visit_id = $visitId;
                    """;
                cmd.Parameters.AddWithValue("$status", targetStatus.ToString());
                cmd.Parameters.AddWithValue("$seq", nextSeq);
                cmd.Parameters.AddWithValue("$visitId", visit.VisitId);
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await SyncNormalizedStatusAsync(
                conn, tx, visit.VisitId, canonicalRoom, targetStatus,
                priority: 0, sortOrder: nextSeq, isReturned: false,
                nowIso, completedAtIso: null, cancellationToken).ConfigureAwait(false);

            int pos = await ComputeVisitPositionInQueueAsync(conn, tx, visit.VisitId, targetStatus, cancellationToken)
                .ConfigureAwait(false);

            ScheduledVisit updated = enrichedVisit with
            {
                Status = targetStatus,
                QueueEnteredSeq = nextSeq,
                CalledAtUtc = null
            };

            var result = new VisitTransitionResult(
                Visit: updated.ToDto(pos, QueueLanes.Fifo),
                PreviousStatus: visit.Status,
                NewStatus: targetStatus,
                PositionInNewQueue: pos,
                Message: $"{decision.Reason} Vị trí trong hàng chờ: #{pos}.",
                PendingOrderId: orderId);

            await SaveIdempotencyAsync(
                conn, tx, clientRequestId, ProtocolActions.OrderParaclinical, result, now, cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return WorkflowResult<VisitTransitionResult>.Success(result);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkflowResult<VisitTransitionResult>> CompleteRoomAsync(
        string clientRequestId,
        CompleteRoomPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        ArgumentNullException.ThrowIfNull(payload);

        if (string.IsNullOrWhiteSpace(payload.VisitId))
        {
            return WorkflowResult<VisitTransitionResult>.Failure(ProtocolErrorCodes.BadRequest, "visitId là bắt buộc.");
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                VisitTransitionResult cached = JsonSerializer.Deserialize<VisitTransitionResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached COMPLETE_ROOM payload could not be deserialized.");
                return WorkflowResult<VisitTransitionResult>.Success(cached, isDuplicate: true);
            }

            ScheduledVisit? visit = await ReadScheduledVisitByIdAsync(conn, tx, payload.VisitId.Trim(), cancellationToken)
                .ConfigureAwait(false);
            if (visit is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(
                    ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám '{payload.VisitId}'.");
            }

            StateTransitionDecision decision = PatientStateMachine.ValidateCompleteParaclinicalRoom(visit, payload.RoomName);
            if (!decision.Allowed)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(decision.ErrorCode!, decision.Reason);
            }

            string canonicalRoom = ClinicRooms.Normalize(payload.RoomName)!;
            bool doneAudiometry = visit.HasDoneAudiometry || canonicalRoom == ClinicRooms.Room2;
            bool doneEndoscopy = visit.HasDoneEndoscopy || canonicalRoom == ClinicRooms.Room3;
            long nextSeq = await AllocateQueueEnteredSeqAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            string nowIso = now.ToString("O");

            await using (SqliteCommand updateVisit = conn.CreateCommand())
            {
                updateVisit.Transaction = tx;
                updateVisit.CommandText = """
                    UPDATE Registrations
                    SET status = $status,
                        queue_entered_seq = $seq,
                        called_at_utc = NULL,
                        has_done_audiometry = $doneAudio,
                        has_done_endoscopy = $doneEndo
                    WHERE visit_id = $visitId;
                    """;
                updateVisit.Parameters.AddWithValue("$status", PatientStatus.DA_QUAY_LAI_P1.ToString());
                updateVisit.Parameters.AddWithValue("$seq", nextSeq);
                updateVisit.Parameters.AddWithValue("$doneAudio", doneAudiometry ? 1 : 0);
                updateVisit.Parameters.AddWithValue("$doneEndo", doneEndoscopy ? 1 : 0);
                updateVisit.Parameters.AddWithValue("$visitId", visit.VisitId);
                await updateVisit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await SyncNormalizedStatusAsync(
                conn, tx, visit.VisitId, ClinicRooms.Room1, PatientStatus.DA_QUAY_LAI_P1,
                priority: 0, sortOrder: nextSeq, isReturned: true,
                nowIso, completedAtIso: null, cancellationToken).ConfigureAwait(false);

            // Mark matching same-visit OR carried-over pending order COMPLETED in F3 PendingOrders table.
            await using (SqliteCommand completeOrder = conn.CreateCommand())
            {
                completeOrder.Transaction = tx;
                completeOrder.CommandText = """
                    UPDATE PendingOrders
                    SET status = $completed,
                        completed_in_visit_id = $visitId,
                        completed_at_utc = $now
                    WHERE target_room = $room
                      AND status IN ('PENDING', 'IN_PROGRESS')
                      AND (
                            order_id = $activeOrderId
                            OR (visit_id = $visitId AND is_for_next_visit = 0)
                            OR completed_in_visit_id = $visitId
                          );
                    """;
                completeOrder.Parameters.AddWithValue("$completed", ClinicDbConstants.OrderStatusCompleted);
                completeOrder.Parameters.AddWithValue("$visitId", visit.VisitId);
                completeOrder.Parameters.AddWithValue("$now", nowIso);
                completeOrder.Parameters.AddWithValue("$room", canonicalRoom);
                completeOrder.Parameters.AddWithValue("$activeOrderId", (object?)visit.ActivePendingOrderId ?? string.Empty);
                await completeOrder.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Persist diagnostic result into F3 EndoscopyResults / AudiometryResults when summary or fileId is supplied.
            if (!string.IsNullOrWhiteSpace(payload.FileId) || !string.IsNullOrWhiteSpace(payload.ResultSummary))
            {
                string filePath = string.Empty;
                string sha256 = string.Empty;
                string? validFileId = null;

                if (!string.IsNullOrWhiteSpace(payload.FileId))
                {
                    await using SqliteCommand metaCmd = conn.CreateCommand();
                    metaCmd.Transaction = tx;
                    metaCmd.CommandText = "SELECT relative_path, sha256 FROM FileMetadata WHERE file_id = $fileId LIMIT 1;";
                    metaCmd.Parameters.AddWithValue("$fileId", payload.FileId.Trim());
                    await using SqliteDataReader metaReader = await metaCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (await metaReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        validFileId = payload.FileId.Trim();
                        filePath = metaReader.GetString(0);
                        sha256 = metaReader.GetString(1);
                    }
                }

                string table = canonicalRoom == ClinicRooms.Room3 ? "EndoscopyResults" : "AudiometryResults";
                string prefix = canonicalRoom == ClinicRooms.Room3 ? "ENDO" : "AUDIO";
                await using SqliteCommand insertRes = conn.CreateCommand();
                insertRes.Transaction = tx;
                insertRes.CommandText = $"""
                    INSERT INTO {table}
                        (result_id, visit_id, patient_code, file_id, file_path, sha256, description, performed_at_utc)
                    VALUES
                        ($id, $visitId, $patientCode, $fileId, $filePath, $sha256, $desc, $now);
                    """;
                insertRes.Parameters.AddWithValue("$id", $"{prefix}-{Guid.NewGuid():N}");
                insertRes.Parameters.AddWithValue("$visitId", visit.VisitId);
                insertRes.Parameters.AddWithValue("$patientCode", visit.PatientCode);
                insertRes.Parameters.AddWithValue("$fileId", (object?)validFileId ?? DBNull.Value);
                insertRes.Parameters.AddWithValue("$filePath", filePath);
                insertRes.Parameters.AddWithValue("$sha256", sha256);
                insertRes.Parameters.AddWithValue("$desc", payload.ResultSummary ?? string.Empty);
                insertRes.Parameters.AddWithValue("$now", nowIso);
                await insertRes.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            int posInRoom1 = await ComputeVisitPositionInQueueAsync(
                conn, tx, visit.VisitId, PatientStatus.DA_QUAY_LAI_P1, cancellationToken).ConfigureAwait(false);

            ScheduledVisit updated = visit with
            {
                Status = PatientStatus.DA_QUAY_LAI_P1,
                QueueEnteredSeq = nextSeq,
                CalledAtUtc = null,
                HasDoneAudiometry = doneAudiometry,
                HasDoneEndoscopy = doneEndoscopy
            };

            var result = new VisitTransitionResult(
                Visit: updated.ToDto(posInRoom1, QueueLanes.Returned),
                PreviousStatus: visit.Status,
                NewStatus: PatientStatus.DA_QUAY_LAI_P1,
                PositionInNewQueue: posInRoom1,
                Message: $"{decision.Reason} Vị trí hiện tại trong hàng chờ Phòng 1: #{posInRoom1}.");

            await SaveIdempotencyAsync(
                conn, tx, clientRequestId, ProtocolActions.CompleteRoom, result, now, cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return WorkflowResult<VisitTransitionResult>.Success(result);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkflowResult<VisitTransitionResult>> IssuePrescriptionAsync(
        string clientRequestId,
        IssuePrescriptionPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        ArgumentNullException.ThrowIfNull(payload);

        if (string.IsNullOrWhiteSpace(payload.VisitId))
        {
            return WorkflowResult<VisitTransitionResult>.Failure(ProtocolErrorCodes.BadRequest, "visitId là bắt buộc.");
        }

        if (string.IsNullOrWhiteSpace(payload.Diagnosis) || string.IsNullOrWhiteSpace(payload.Medications))
        {
            return WorkflowResult<VisitTransitionResult>.Failure(
                ProtocolErrorCodes.BadRequest,
                "diagnosis (chẩn đoán) và medications (danh sách thuốc) là bắt buộc khi kê toa.");
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                VisitTransitionResult cached = JsonSerializer.Deserialize<VisitTransitionResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached ISSUE_PRESCRIPTION payload could not be deserialized.");
                return WorkflowResult<VisitTransitionResult>.Success(cached, isDuplicate: true);
            }

            ScheduledVisit? visit = await ReadScheduledVisitByIdAsync(conn, tx, payload.VisitId.Trim(), cancellationToken)
                .ConfigureAwait(false);
            if (visit is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(
                    ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám '{payload.VisitId}'.");
            }

            bool rxExists = visit.HasPrescription || await ReadPrescriptionByVisitCoreAsync(conn, tx, visit.VisitId, cancellationToken).ConfigureAwait(false) is not null;
            ScheduledVisit enriched = visit with { HasPrescription = rxExists };

            StateTransitionDecision decision = PatientStateMachine.ValidateIssuePrescription(enriched, payload.FollowUpOrderRoom);
            if (!decision.Allowed)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(decision.ErrorCode!, decision.Reason);
            }

            string? canonicalFollowUp = string.IsNullOrWhiteSpace(payload.FollowUpOrderRoom)
                ? null
                : ClinicRooms.Normalize(payload.FollowUpOrderRoom);

            long nextSeq = await AllocateQueueEnteredSeqAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            string nowIso = now.ToString("O");
            string prescriptionId = $"RX-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
            string? pendingOrderId = null;

            await using (SqliteCommand insertRx = conn.CreateCommand())
            {
                insertRx.Transaction = tx;
                insertRx.CommandText = """
                    INSERT INTO Prescriptions (
                        prescription_id, visit_id, patient_code, diagnosis, medications_json,
                        notes, follow_up_date, dispensed, dispensed_at_utc, created_at_utc
                    )
                    VALUES (
                        $rxId, $visitId, $patientCode, $diagnosis, $medicationsJson,
                        $notes, $followUpDate, 0, NULL, $now
                    );
                    """;
                insertRx.Parameters.AddWithValue("$rxId", prescriptionId);
                insertRx.Parameters.AddWithValue("$visitId", visit.VisitId);
                insertRx.Parameters.AddWithValue("$patientCode", visit.PatientCode);
                insertRx.Parameters.AddWithValue("$diagnosis", payload.Diagnosis.Trim());
                insertRx.Parameters.AddWithValue("$medicationsJson", payload.Medications.Trim());
                insertRx.Parameters.AddWithValue("$notes", (object?)payload.Notes ?? DBNull.Value);
                insertRx.Parameters.AddWithValue("$followUpDate", (object?)NormalizeFollowUpDate(payload.FollowUpDate) ?? DBNull.Value);
                insertRx.Parameters.AddWithValue("$now", nowIso);
                await insertRx.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (canonicalFollowUp is not null)
            {
                pendingOrderId = $"ORD-{Guid.NewGuid():N}";
                string orderType = canonicalFollowUp == ClinicRooms.Room2
                    ? ClinicDbConstants.OrderTypeAudiometry
                    : ClinicDbConstants.OrderTypeEndoscopy;

                await using SqliteCommand insertPo = conn.CreateCommand();
                insertPo.Transaction = tx;
                insertPo.CommandText = """
                    INSERT INTO PendingOrders (
                        order_id, visit_id, patient_code, order_type, target_room,
                        status, is_for_next_visit, completed_in_visit_id, notes, created_at_utc, completed_at_utc
                    )
                    VALUES (
                        $orderId, $visitId, $patientCode, $orderType, $targetRoom,
                        $status, 1, NULL, $notes, $now, NULL
                    );
                    """;
                insertPo.Parameters.AddWithValue("$orderId", pendingOrderId);
                insertPo.Parameters.AddWithValue("$visitId", visit.VisitId);
                insertPo.Parameters.AddWithValue("$patientCode", visit.PatientCode);
                insertPo.Parameters.AddWithValue("$orderType", orderType);
                insertPo.Parameters.AddWithValue("$targetRoom", canonicalFollowUp);
                insertPo.Parameters.AddWithValue("$status", ClinicDbConstants.OrderStatusPending);
                insertPo.Parameters.AddWithValue("$notes", (object?)payload.Notes ?? DBNull.Value);
                insertPo.Parameters.AddWithValue("$now", nowIso);
                await insertPo.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand updateVisit = conn.CreateCommand())
            {
                updateVisit.Transaction = tx;
                updateVisit.CommandText = """
                    UPDATE Registrations
                    SET status = $status,
                        has_prescription = 1,
                        follow_up_order_room = $followUpRoom,
                        follow_up_date = $followUpDate,
                        queue_entered_seq = $seq,
                        called_at_utc = NULL
                    WHERE visit_id = $visitId;
                    """;
                updateVisit.Parameters.AddWithValue("$status", PatientStatus.CHO_QUAY_THUOC.ToString());
                updateVisit.Parameters.AddWithValue("$followUpRoom", (object?)canonicalFollowUp ?? DBNull.Value);
                updateVisit.Parameters.AddWithValue("$followUpDate", (object?)payload.FollowUpDate ?? DBNull.Value);
                updateVisit.Parameters.AddWithValue("$seq", nextSeq);
                updateVisit.Parameters.AddWithValue("$visitId", visit.VisitId);
                await updateVisit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await SyncNormalizedStatusAsync(
                conn, tx, visit.VisitId, ClinicDbConstants.Pharmacy, PatientStatus.CHO_QUAY_THUOC,
                priority: 0, sortOrder: nextSeq, isReturned: false,
                nowIso, completedAtIso: null, cancellationToken).ConfigureAwait(false);

            int posInPharmacy = await ComputeVisitPositionInQueueAsync(
                conn, tx, visit.VisitId, PatientStatus.CHO_QUAY_THUOC, cancellationToken).ConfigureAwait(false);

            ScheduledVisit updated = enriched with
            {
                Status = PatientStatus.CHO_QUAY_THUOC,
                HasPrescription = true,
                FollowUpOrderRoom = canonicalFollowUp,
                FollowUpDate = payload.FollowUpDate,
                QueueEnteredSeq = nextSeq,
                CalledAtUtc = null
            };

            string msg = canonicalFollowUp is null
                ? $"{decision.Reason} Vị trí tại Quầy thuốc: #{posInPharmacy}."
                : $"{decision.Reason} Đã lưu chỉ định treo cho lần tái khám: {ClinicRooms.GetDisplayName(canonicalFollowUp)}. Vị trí tại Quầy thuốc: #{posInPharmacy}.";

            var result = new VisitTransitionResult(
                Visit: updated.ToDto(posInPharmacy, QueueLanes.Fifo),
                PreviousStatus: visit.Status,
                NewStatus: PatientStatus.CHO_QUAY_THUOC,
                PositionInNewQueue: posInPharmacy,
                Message: msg,
                PrescriptionId: prescriptionId,
                PendingOrderId: pendingOrderId);

            await SaveIdempotencyAsync(
                conn, tx, clientRequestId, ProtocolActions.IssuePrescription, result, now, cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return WorkflowResult<VisitTransitionResult>.Success(result);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkflowResult<VisitTransitionResult>> DispenseMedicineAsync(
        string clientRequestId,
        DispenseMedicinePayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        ArgumentNullException.ThrowIfNull(payload);

        if (string.IsNullOrWhiteSpace(payload.VisitId))
        {
            return WorkflowResult<VisitTransitionResult>.Failure(ProtocolErrorCodes.BadRequest, "visitId là bắt buộc.");
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                VisitTransitionResult cached = JsonSerializer.Deserialize<VisitTransitionResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached DISPENSE_MEDICINE payload could not be deserialized.");
                return WorkflowResult<VisitTransitionResult>.Success(cached, isDuplicate: true);
            }

            ScheduledVisit? visit = await ReadScheduledVisitByIdAsync(conn, tx, payload.VisitId.Trim(), cancellationToken)
                .ConfigureAwait(false);
            if (visit is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(
                    ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám '{payload.VisitId}'.");
            }

            PrescriptionRecord? rx = await ReadPrescriptionByVisitCoreAsync(conn, tx, visit.VisitId, cancellationToken)
                .ConfigureAwait(false);
            ScheduledVisit enriched = visit with { HasPrescription = visit.HasPrescription || rx is not null };

            StateTransitionDecision decision = PatientStateMachine.ValidateDispenseMedicine(enriched);
            if (!decision.Allowed)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(decision.ErrorCode!, decision.Reason);
            }

            var now = DateTimeOffset.UtcNow;
            string nowIso = now.ToString("O");

            await using (SqliteCommand rxCmd = conn.CreateCommand())
            {
                rxCmd.Transaction = tx;
                rxCmd.CommandText = """
                    UPDATE Prescriptions
                    SET dispensed = 1, dispensed_at_utc = $now
                    WHERE visit_id = $visitId;
                    """;
                rxCmd.Parameters.AddWithValue("$now", nowIso);
                rxCmd.Parameters.AddWithValue("$visitId", visit.VisitId);
                await rxCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand updateVisit = conn.CreateCommand())
            {
                updateVisit.Transaction = tx;
                updateVisit.CommandText = """
                    UPDATE Registrations
                    SET status = $status, completed_at_utc = $now
                    WHERE visit_id = $visitId;
                    """;
                updateVisit.Parameters.AddWithValue("$status", PatientStatus.HOAN_TAT.ToString());
                updateVisit.Parameters.AddWithValue("$now", nowIso);
                updateVisit.Parameters.AddWithValue("$visitId", visit.VisitId);
                await updateVisit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await SyncNormalizedStatusAsync(
                conn, tx, visit.VisitId, ClinicDbConstants.Pharmacy, PatientStatus.HOAN_TAT,
                priority: 0, sortOrder: null, isReturned: false,
                nowIso, completedAtIso: nowIso, cancellationToken).ConfigureAwait(false);

            ScheduledVisit updated = enriched with
            {
                Status = PatientStatus.HOAN_TAT,
                CompletedAtUtc = now
            };

            var result = new VisitTransitionResult(
                Visit: updated.ToDto(positionInQueue: 0, lane: QueueLanes.Completed),
                PreviousStatus: visit.Status,
                NewStatus: PatientStatus.HOAN_TAT,
                PositionInNewQueue: 0,
                Message: decision.Reason);

            await SaveIdempotencyAsync(
                conn, tx, clientRequestId, ProtocolActions.DispenseMedicine, result, now, cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return WorkflowResult<VisitTransitionResult>.Success(result);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WorkflowResult<PendingOrderResult>> CreatePendingOrderIdempotentAsync(
        string clientRequestId,
        CreatePendingOrderPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        ArgumentNullException.ThrowIfNull(payload);

        if (string.IsNullOrWhiteSpace(payload.PatientCode))
        {
            return WorkflowResult<PendingOrderResult>.Failure(ProtocolErrorCodes.BadRequest, "patientCode là bắt buộc.");
        }

        string? canonicalRoom = ClinicRooms.Normalize(payload.TargetRoom);
        if (!ClinicRooms.IsParaclinicalRoom(canonicalRoom))
        {
            return WorkflowResult<PendingOrderResult>.Failure(
                ProtocolErrorCodes.InvalidRoom,
                $"Phòng chỉ định treo không hợp lệ: '{payload.TargetRoom}'. Chỉ chấp nhận PHONG_2 hoặc PHONG_3.");
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                PendingOrderResult cached = JsonSerializer.Deserialize<PendingOrderResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached CREATE_PENDING_ORDER payload could not be deserialized.");
                return WorkflowResult<PendingOrderResult>.Success(cached, isDuplicate: true);
            }

            string patientCode = payload.PatientCode.Trim();
            string? resolvedVisitId = payload.SourceVisitId?.Trim();
            if (string.IsNullOrWhiteSpace(resolvedVisitId))
            {
                await using SqliteCommand findVisit = conn.CreateCommand();
                findVisit.Transaction = tx;
                findVisit.CommandText = """
                    SELECT visit_id FROM Visits
                    WHERE LOWER(patient_code) = LOWER($code)
                    ORDER BY queue_number DESC
                    LIMIT 1;
                    """;
                findVisit.Parameters.AddWithValue("$code", patientCode);
                resolvedVisitId = await findVisit.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            }

            if (string.IsNullOrWhiteSpace(resolvedVisitId))
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<PendingOrderResult>.Failure(
                    ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám trước đó cho bệnh nhân '{patientCode}' để gắn chỉ định treo.");
            }

            var now = DateTimeOffset.UtcNow;
            string nowIso = now.ToString("O");
            string orderId = $"ORD-{Guid.NewGuid():N}";
            string orderType = canonicalRoom == ClinicRooms.Room2
                ? ClinicDbConstants.OrderTypeAudiometry
                : ClinicDbConstants.OrderTypeEndoscopy;

            await using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO PendingOrders (
                        order_id, visit_id, patient_code, order_type, target_room,
                        status, is_for_next_visit, completed_in_visit_id, notes, created_at_utc, completed_at_utc
                    )
                    VALUES (
                        $orderId, $visitId, $patientCode, $orderType, $targetRoom,
                        $status, 1, NULL, $notes, $now, NULL
                    );
                    """;
                cmd.Parameters.AddWithValue("$orderId", orderId);
                cmd.Parameters.AddWithValue("$visitId", resolvedVisitId);
                cmd.Parameters.AddWithValue("$patientCode", patientCode);
                cmd.Parameters.AddWithValue("$orderType", orderType);
                cmd.Parameters.AddWithValue("$targetRoom", canonicalRoom!);
                cmd.Parameters.AddWithValue("$status", ClinicDbConstants.OrderStatusPending);
                cmd.Parameters.AddWithValue("$notes", (object?)payload.Notes ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$now", nowIso);
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var result = new PendingOrderResult(
                OrderId: orderId,
                PatientCode: patientCode,
                TargetRoom: canonicalRoom!,
                Status: ClinicDbConstants.OrderStatusPending,
                FollowUpDate: payload.FollowUpDate,
                SourceVisitId: resolvedVisitId,
                Notes: payload.Notes,
                CreatedAtUtc: now);

            await SaveIdempotencyAsync(
                conn, tx, clientRequestId, ProtocolActions.CreatePendingOrder, result, now, cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return WorkflowResult<PendingOrderResult>.Success(result);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<QueueSnapshotResult> GetClinicQueueSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        SchedulerCursor cursor = await ReadSchedulerCursorAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        List<ScheduledVisit> allRecords = await ReadAllScheduledVisitsAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        List<ScheduledVisit> waitingP1 = allRecords
            .Where(v => v.Status is PatientStatus.CHO_PHONG_1 or PatientStatus.DA_QUAY_LAI_P1)
            .ToList();
        IReadOnlyList<ProjectedQueueItem> projectedP1 = QueueSchedulerRules.ProjectRoom1Queue(waitingP1, cursor);

        List<QueueEntryDto> activeP1 = allRecords
            .Where(v => v.Status == PatientStatus.DANG_KHAM_P1)
            .OrderBy(v => v.CalledAtUtc ?? v.RegisteredAtUtc)
            .ThenBy(v => v.QueueNumber)
            .Select(v => v.ToDto(0, QueueLanes.Active))
            .ToList();

        List<ScheduledVisit> waitingP2 = allRecords.Where(v => v.Status == PatientStatus.CHO_PHONG_2).ToList();
        IReadOnlyList<ProjectedQueueItem> projectedP2 = QueueSchedulerRules.ProjectFifoQueue(waitingP2, ClinicRooms.Room2);

        List<ScheduledVisit> waitingP3 = allRecords.Where(v => v.Status == PatientStatus.CHO_PHONG_3).ToList();
        IReadOnlyList<ProjectedQueueItem> projectedP3 = QueueSchedulerRules.ProjectFifoQueue(waitingP3, ClinicRooms.Room3);

        List<ScheduledVisit> waitingP4 = allRecords.Where(v => v.Status == PatientStatus.CHO_QUAY_THUOC).ToList();
        IReadOnlyList<ProjectedQueueItem> projectedP4 = QueueSchedulerRules.ProjectFifoQueue(waitingP4, ClinicRooms.Room4);

        var posLookup = new Dictionary<string, (int Position, string Lane)>(allRecords.Count);
        foreach (ProjectedQueueItem item in projectedP1)
        {
            posLookup[item.Visit.VisitId] = (item.PositionInQueue, item.Lane);
        }

        foreach (ProjectedQueueItem item in projectedP2)
        {
            posLookup[item.Visit.VisitId] = (item.PositionInQueue, item.Lane);
        }

        foreach (ProjectedQueueItem item in projectedP3)
        {
            posLookup[item.Visit.VisitId] = (item.PositionInQueue, item.Lane);
        }

        foreach (ProjectedQueueItem item in projectedP4)
        {
            posLookup[item.Visit.VisitId] = (item.PositionInQueue, item.Lane);
        }

        List<QueueEntryDto> room1WaitingDtos = projectedP1.Select(x => x.Visit.ToDto(x.PositionInQueue, x.Lane)).ToList();
        List<QueueEntryDto> room2WaitingDtos = projectedP2.Select(x => x.Visit.ToDto(x.PositionInQueue, x.Lane)).ToList();
        List<QueueEntryDto> room3WaitingDtos = projectedP3.Select(x => x.Visit.ToDto(x.PositionInQueue, x.Lane)).ToList();
        List<QueueEntryDto> room4WaitingDtos = projectedP4.Select(x => x.Visit.ToDto(x.PositionInQueue, x.Lane)).ToList();

        var room1Dto = new RoomQueueDto(
            ClinicRooms.Room1, ClinicRooms.GetDisplayName(ClinicRooms.Room1),
            activeP1, room1WaitingDtos, room1WaitingDtos.Count);

        var room2Dto = new RoomQueueDto(
            ClinicRooms.Room2, ClinicRooms.GetDisplayName(ClinicRooms.Room2),
            room2WaitingDtos.Where(x => x.CalledAtUtc is not null).ToList(),
            room2WaitingDtos, room2WaitingDtos.Count);

        var room3Dto = new RoomQueueDto(
            ClinicRooms.Room3, ClinicRooms.GetDisplayName(ClinicRooms.Room3),
            room3WaitingDtos.Where(x => x.CalledAtUtc is not null).ToList(),
            room3WaitingDtos, room3WaitingDtos.Count);

        var room4Dto = new RoomQueueDto(
            ClinicRooms.Room4, ClinicRooms.GetDisplayName(ClinicRooms.Room4),
            room4WaitingDtos.Where(x => x.CalledAtUtc is not null).ToList(),
            room4WaitingDtos, room4WaitingDtos.Count);

        int completedCount = allRecords.Count(v => v.Status == PatientStatus.HOAN_TAT);

        List<QueueEntryDto> allVisitDtos = allRecords
            .OrderBy(v => v.QueueNumber)
            .Select(v =>
            {
                if (posLookup.TryGetValue(v.VisitId, out (int Position, string Lane) slot))
                {
                    return v.ToDto(slot.Position, slot.Lane);
                }

                string lane = v.Status == PatientStatus.HOAN_TAT ? QueueLanes.Completed : QueueLanes.Active;
                return v.ToDto(0, lane);
            })
            .ToList();

        return new QueueSnapshotResult(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            SchedulerState: cursor.ToDto(),
            Room1: room1Dto,
            Room2: room2Dto,
            Room3: room3Dto,
            Room4: room4Dto,
            CompletedCount: completedCount,
            TotalRegistrations: allRecords.Count,
            AllVisits: allVisitDtos);
    }

    public async Task<PatientPositionResult> GetPatientPositionAsync(
        GetPatientPositionPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);

        QueueSnapshotResult snapshot = await GetClinicQueueSnapshotAsync(cancellationToken).ConfigureAwait(false);
        QueueEntryDto? match = null;

        if (!string.IsNullOrWhiteSpace(payload.VisitId))
        {
            match = snapshot.AllVisits.FirstOrDefault(
                v => string.Equals(v.VisitId, payload.VisitId.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else if (!string.IsNullOrWhiteSpace(payload.PatientCode))
        {
            match = snapshot.AllVisits
                .Where(v => string.Equals(v.PatientCode, payload.PatientCode.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(v => v.QueueNumber)
                .FirstOrDefault();
        }

        if (match is null)
        {
            return new PatientPositionResult(
                Found: false,
                Patient: null,
                PositionInRoomQueue: 0,
                TotalWaitingInRoom: 0,
                RoomName: null,
                Explanation: "Không tìm thấy bệnh nhân theo mã lượt khám hoặc mã bệnh nhân đã cung cấp.");
        }

        int totalInRoom = match.RoomName switch
        {
            ClinicRooms.Room1 => snapshot.Room1.WaitingCount,
            ClinicRooms.Room2 => snapshot.Room2.WaitingCount,
            ClinicRooms.Room3 => snapshot.Room3.WaitingCount,
            ClinicRooms.Room4 => snapshot.Room4.WaitingCount,
            _ => 0
        };

        string explanation = match.PositionInQueue > 0
            ? $"Bệnh nhân {match.FullName} ({match.TicketCode}, STT #{match.QueueNumber}) đang ở trạng thái {match.StatusDisplay}, đứng vị trí #{match.PositionInQueue}/{totalInRoom} tại {ClinicRooms.GetDisplayName(match.RoomName)} (làn: {match.Lane})."
            : $"Bệnh nhân {match.FullName} ({match.TicketCode}, STT #{match.QueueNumber}) hiện ở trạng thái {match.StatusDisplay} (không nằm trong hàng chờ).";

        return new PatientPositionResult(
            Found: true,
            Patient: match,
            PositionInRoomQueue: match.PositionInQueue,
            TotalWaitingInRoom: totalInRoom,
            RoomName: match.RoomName,
            Explanation: explanation);
    }

    public async Task<SessionSummaryResult> GetWorkflowSessionSummaryAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (PatientStatus st in PatientStateMachine.AllValidStates)
        {
            counts[st.ToString()] = 0;
        }

        int total = 0;
        int invalidStateCount = 0;
        var deadlockedVisitIds = new List<string>();

        await using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT {ScheduledVisitSelectColumns} FROM Registrations ORDER BY queue_number ASC;";
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                total++;
                string rawStatus = reader.GetString(6);
                string visitId = reader.GetString(1);

                if (!Enum.TryParse<PatientStatus>(rawStatus, ignoreCase: false, out PatientStatus parsedStatus)
                    || !Enum.IsDefined(parsedStatus))
                {
                    invalidStateCount++;
                    deadlockedVisitIds.Add(visitId);
                    continue;
                }

                counts[parsedStatus.ToString()] = counts.GetValueOrDefault(parsedStatus.ToString()) + 1;

                ScheduledVisit visit = MapScheduledVisit(reader, parsedStatus);
                if (PatientStateMachine.IsDeadlocked(visit))
                {
                    deadlockedVisitIds.Add(visitId);
                }
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        int sumOfCounts = counts.Values.Sum();
        bool isConsistent = total == sumOfCounts && invalidStateCount == 0 && deadlockedVisitIds.Count == 0;

        return new SessionSummaryResult(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            TotalRegistrations: total,
            SumOfStatusCounts: sumOfCounts,
            CountsByStatus: counts,
            InvalidStateCount: invalidStateCount,
            DeadlockedVisitIds: deadlockedVisitIds,
            IsConsistent: isConsistent);
    }

    public async Task<SearchPatientsResult> SearchPatientsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        string pattern = $"%{(query ?? string.Empty).Trim()}%";

        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.patient_code,
                   p.full_name,
                   p.phone,
                   (
                       SELECT o.target_room
                       FROM PendingOrders o
                       WHERE o.patient_code = p.patient_code
                         AND o.is_for_next_visit = 1
                         AND o.status = 'PENDING'
                       ORDER BY o.created_at_utc ASC
                       LIMIT 1
                   ) AS pending_room,
                   (
                       SELECT o.notes
                       FROM PendingOrders o
                       WHERE o.patient_code = p.patient_code
                         AND o.is_for_next_visit = 1
                         AND o.status = 'PENDING'
                       ORDER BY o.created_at_utc ASC
                       LIMIT 1
                   ) AS pending_note
            FROM Patients p
            WHERE p.patient_code LIKE $pattern OR p.full_name LIKE $pattern
            ORDER BY p.updated_at_utc DESC
            LIMIT 50;
            """;
        cmd.Parameters.AddWithValue("$pattern", pattern);

        var patients = new List<PatientSummaryDto>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            patients.Add(new PatientSummaryDto(
                PatientCode: reader.GetString(0),
                FullName: reader.GetString(1),
                Phone: reader.IsDBNull(2) ? null : reader.GetString(2),
                PendingOrderRoom: reader.IsDBNull(3) ? null : reader.GetString(3),
                PendingOrderNote: reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return new SearchPatientsResult(patients);
    }

    // ------------------------------------------------------------------
    // F1 file metadata & idempotency lookup
    // ------------------------------------------------------------------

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
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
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
                    SET status = $status, has_prescription = 1, follow_up_date = COALESCE($followUpDate, follow_up_date)
                    WHERE visit_id = $visitId AND status != 'HOAN_TAT';
                    """;
                regCmd.Parameters.AddWithValue("$status", pharmacyStatus);
                regCmd.Parameters.AddWithValue("$followUpDate", (object?)followUpText ?? DBNull.Value);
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
                regCmd.CommandText = "UPDATE Registrations SET status = $done, completed_at_utc = $now WHERE visit_id = $visitId;";
                regCmd.Parameters.AddWithValue("$done", doneStatus);
                regCmd.Parameters.AddWithValue("$now", nowIso);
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
    // Internal transactional helpers (shared across F1/F2/F3)
    // ------------------------------------------------------------------

    private static async Task SyncNormalizedStatusAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string visitId,
        string roomName,
        PatientStatus status,
        int priority,
        double? sortOrder,
        bool isReturned,
        string nowIso,
        string? completedAtIso,
        CancellationToken cancellationToken)
    {
        string statusText = status.ToString();

        await using (SqliteCommand visitCmd = conn.CreateCommand())
        {
            visitCmd.Transaction = tx;
            visitCmd.CommandText = """
                UPDATE Visits
                SET status = $status,
                    updated_at_utc = $updatedAt,
                    completed_at_utc = COALESCE($completedAt, completed_at_utc)
                WHERE visit_id = $visitId;
                """;
            visitCmd.Parameters.AddWithValue("$status", statusText);
            visitCmd.Parameters.AddWithValue("$updatedAt", nowIso);
            visitCmd.Parameters.AddWithValue("$completedAt", (object?)completedAtIso ?? DBNull.Value);
            visitCmd.Parameters.AddWithValue("$visitId", visitId);
            await visitCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (SqliteCommand queueCmd = conn.CreateCommand())
        {
            queueCmd.Transaction = tx;
            queueCmd.CommandText = sortOrder.HasValue
                ? """
                  UPDATE QueueEntries
                  SET room_name = $roomName,
                      status = $status,
                      priority = $priority,
                      sort_order = $sortOrder,
                      is_returned = $isReturned,
                      updated_at_utc = $updatedAt
                  WHERE visit_id = $visitId;
                  """
                : """
                  UPDATE QueueEntries
                  SET room_name = $roomName,
                      status = $status,
                      priority = $priority,
                      is_returned = $isReturned,
                      updated_at_utc = $updatedAt
                  WHERE visit_id = $visitId;
                  """;
            queueCmd.Parameters.AddWithValue("$roomName", roomName);
            queueCmd.Parameters.AddWithValue("$status", statusText);
            queueCmd.Parameters.AddWithValue("$priority", priority);
            if (sortOrder.HasValue)
            {
                queueCmd.Parameters.AddWithValue("$sortOrder", sortOrder.Value);
            }
            queueCmd.Parameters.AddWithValue("$isReturned", isReturned ? 1 : 0);
            queueCmd.Parameters.AddWithValue("$updatedAt", nowIso);
            queueCmd.Parameters.AddWithValue("$visitId", visitId);
            await queueCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> HasSameVisitOrderAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string visitId,
        string orderType,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1
            FROM PendingOrders
            WHERE order_type = $orderType
              AND status != 'CANCELLED'
              AND ((visit_id = $visitId AND is_for_next_visit = 0) OR completed_in_visit_id = $visitId)
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$orderType", orderType);
        cmd.Parameters.AddWithValue("$visitId", visitId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static string? NormalizeFollowUpDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (DateOnly.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed))
        {
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto))
        {
            return dto.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return raw.Trim();
    }

    private static async Task<string?> LookupIdempotencyAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string clientRequestId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT response_json FROM IdempotencyLogs WHERE client_request_id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", clientRequestId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private static async Task SaveIdempotencyAsync<T>(
        SqliteConnection conn,
        SqliteTransaction tx,
        string clientRequestId,
        string action,
        T payload,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(payload, FrameCodec.JsonOptions);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO IdempotencyLogs (client_request_id, action, response_json, created_at_utc)
            VALUES ($id, $action, $json, $createdAt);
            """;
        cmd.Parameters.AddWithValue("$id", clientRequestId);
        cmd.Parameters.AddWithValue("$action", action);
        cmd.Parameters.AddWithValue("$json", json);
        cmd.Parameters.AddWithValue("$createdAt", createdAtUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(string? OrderId, string? TargetRoom)> FindOldestPendingFollowUpOrderAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string patientCode,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT order_id, target_room
            FROM PendingOrders
            WHERE LOWER(patient_code) = LOWER($code)
              AND is_for_next_visit = 1
              AND status = $status
            ORDER BY created_at_utc ASC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$code", patientCode);
        cmd.Parameters.AddWithValue("$status", ClinicDbConstants.OrderStatusPending);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (null, null);
        }

        return (reader.GetString(0), reader.GetString(1));
    }

    private static async Task<SchedulerCursor> ReadSchedulerCursorAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT prefer_returned_next, consecutive_appointed_called FROM SchedulerState WHERE id = 1;";
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new SchedulerCursor();
        }

        return new SchedulerCursor(
            PreferReturnedNext: reader.GetInt32(0) != 0,
            ConsecutiveAppointedCalled: reader.GetInt32(1));
    }

    private static async Task UpdateSchedulerCursorAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        SchedulerCursor cursor,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE SchedulerState
            SET prefer_returned_next = $pref, consecutive_appointed_called = $consec
            WHERE id = 1;
            """;
        cmd.Parameters.AddWithValue("$pref", cursor.PreferReturnedNext ? 1 : 0);
        cmd.Parameters.AddWithValue("$consec", cursor.ConsecutiveAppointedCalled);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(long QueueEnteredSeq, int TicketSeq)> AllocateRegistrationSequencesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        bool hasAppointment,
        CancellationToken cancellationToken)
    {
        long maxQueueEntrySeq;
        await using (SqliteCommand maxSeq = conn.CreateCommand())
        {
            maxSeq.Transaction = tx;
            maxSeq.CommandText = "SELECT COALESCE(MAX(sequence), 0) FROM QueueEntries;";
            maxQueueEntrySeq = Convert.ToInt64(await maxSeq.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        await using (SqliteCommand update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = hasAppointment
                ? """
                  UPDATE SchedulerState
                  SET next_queue_entered_seq = MAX(next_queue_entered_seq, $maxSeq) + 1,
                      next_appointed_ticket_seq = next_appointed_ticket_seq + 1
                  WHERE id = 1;
                  """
                : """
                  UPDATE SchedulerState
                  SET next_queue_entered_seq = MAX(next_queue_entered_seq, $maxSeq) + 1,
                      next_walkin_ticket_seq = next_walkin_ticket_seq + 1
                  WHERE id = 1;
                  """;
            update.Parameters.AddWithValue("$maxSeq", maxQueueEntrySeq);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using SqliteCommand read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = hasAppointment
            ? "SELECT next_queue_entered_seq, next_appointed_ticket_seq FROM SchedulerState WHERE id = 1;"
            : "SELECT next_queue_entered_seq, next_walkin_ticket_seq FROM SchedulerState WHERE id = 1;";
        await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt32(1));
    }

    private static async Task<long> AllocateQueueEnteredSeqAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken cancellationToken)
    {
        await using (SqliteCommand update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE SchedulerState SET next_queue_entered_seq = next_queue_entered_seq + 1 WHERE id = 1;";
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using SqliteCommand read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT next_queue_entered_seq FROM SchedulerState WHERE id = 1;";
        return Convert.ToInt64(await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async Task<int> ComputeVisitPositionInQueueAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string visitId,
        PatientStatus status,
        CancellationToken cancellationToken)
    {
        if (status is PatientStatus.CHO_PHONG_1 or PatientStatus.DA_QUAY_LAI_P1)
        {
            SchedulerCursor cursor = await ReadSchedulerCursorAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            List<ScheduledVisit> waitingP1 = await ReadScheduledVisitsByStatusesAsync(
                conn, tx, [PatientStatus.CHO_PHONG_1, PatientStatus.DA_QUAY_LAI_P1], cancellationToken).ConfigureAwait(false);
            IReadOnlyList<ProjectedQueueItem> projected = QueueSchedulerRules.ProjectRoom1Queue(waitingP1, cursor);
            return projected.FirstOrDefault(x => x.Visit.VisitId == visitId)?.PositionInQueue ?? 0;
        }

        if (status is PatientStatus.CHO_PHONG_2 or PatientStatus.CHO_PHONG_3 or PatientStatus.CHO_QUAY_THUOC)
        {
            string room = PatientStatusMetadata.GetRoomName(status) ?? ClinicRooms.Room2;
            List<ScheduledVisit> waiting = await ReadScheduledVisitsByStatusesAsync(conn, tx, [status], cancellationToken).ConfigureAwait(false);
            IReadOnlyList<ProjectedQueueItem> projected = QueueSchedulerRules.ProjectFifoQueue(waiting, room);
            return projected.FirstOrDefault(x => x.Visit.VisitId == visitId)?.PositionInQueue ?? 0;
        }

        return 0;
    }

    private static async Task<ScheduledVisit?> ReadScheduledVisitByIdAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string visitId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {ScheduledVisitSelectColumns} FROM Registrations WHERE visit_id = $visitId LIMIT 1;";
        cmd.Parameters.AddWithValue("$visitId", visitId);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return MapScheduledVisit(reader, Enum.Parse<PatientStatus>(reader.GetString(6), ignoreCase: false));
    }

    private static async Task<List<ScheduledVisit>> ReadScheduledVisitsByStatusesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<PatientStatus> statuses,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        string[] paramNames = new string[statuses.Count];
        for (int i = 0; i < statuses.Count; i++)
        {
            paramNames[i] = $"$st{i}";
            cmd.Parameters.AddWithValue(paramNames[i], statuses[i].ToString());
        }

        cmd.CommandText = $"""
            SELECT {ScheduledVisitSelectColumns}
            FROM Registrations
            WHERE status IN ({string.Join(", ", paramNames)})
            ORDER BY queue_entered_seq ASC, queue_number ASC;
            """;

        var list = new List<ScheduledVisit>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(MapScheduledVisit(reader, Enum.Parse<PatientStatus>(reader.GetString(6), ignoreCase: false)));
        }

        return list;
    }

    private static async Task<List<ScheduledVisit>> ReadAllScheduledVisitsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {ScheduledVisitSelectColumns} FROM Registrations ORDER BY queue_number ASC;";

        var list = new List<ScheduledVisit>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(MapScheduledVisit(reader, Enum.Parse<PatientStatus>(reader.GetString(6), ignoreCase: false)));
        }

        return list;
    }

    private static ScheduledVisit MapScheduledVisit(SqliteDataReader reader, PatientStatus status)
    {
        int queueNumber = reader.GetInt32(0);
        bool hasAppointment = reader.GetInt32(5) != 0;
        string rawTicket = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
        string ticketCode = string.IsNullOrWhiteSpace(rawTicket)
            ? QueueSchedulerRules.FormatTicketCode(hasAppointment, queueNumber)
            : rawTicket;

        return new ScheduledVisit(
            QueueNumber: queueNumber,
            VisitId: reader.GetString(1),
            TicketCode: ticketCode,
            PatientCode: reader.GetString(3),
            FullName: reader.GetString(4),
            HasAppointment: hasAppointment,
            Status: status,
            QueueEnteredSeq: reader.GetInt64(7),
            PendingOrderRoom: reader.IsDBNull(8) ? null : reader.GetString(8),
            ActivePendingOrderId: reader.IsDBNull(9) ? null : reader.GetString(9),
            HasDoneAudiometry: reader.GetInt32(10) != 0,
            HasDoneEndoscopy: reader.GetInt32(11) != 0,
            HasPrescription: reader.GetInt32(12) != 0,
            FollowUpOrderRoom: reader.IsDBNull(13) ? null : reader.GetString(13),
            FollowUpDate: reader.IsDBNull(14) ? null : reader.GetString(14),
            RegisteredAtUtc: ParseRoundtrip(reader.GetString(15)),
            CalledAtUtc: reader.IsDBNull(16) ? null : ParseRoundtrip(reader.GetString(16)),
            CompletedAtUtc: reader.IsDBNull(17) ? null : ParseRoundtrip(reader.GetString(17)),
            RoutingReason: reader.IsDBNull(18) ? null : reader.GetString(18));
    }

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
        FollowUpDate: r.IsDBNull(6) ? null : TryParseDateOnly(r.GetString(6)),
        Dispensed: r.GetInt32(7) != 0,
        DispensedAtUtc: r.IsDBNull(8) ? null : ParseRoundtrip(r.GetString(8)),
        CreatedAtUtc: ParseRoundtrip(r.GetString(9)));

    private static DateOnly? TryParseDateOnly(string value)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly exact))
        {
            return exact;
        }

        return DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly fallback)
            ? fallback
            : null;
    }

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

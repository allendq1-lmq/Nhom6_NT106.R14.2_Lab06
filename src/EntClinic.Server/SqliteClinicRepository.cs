using System.Globalization;
using System.Text.Json;
using EntClinic.Protocol;
using EntClinic.Server.Scheduling;
using Microsoft.Data.Sqlite;

namespace EntClinic.Server;

/// <summary>
/// SQLite-backed implementation of <see cref="IClinicRepository"/>.
/// Uses WAL mode, <c>synchronous = FULL</c>, UNIQUE constraints, and serialized write transactions
/// for crash recovery (D4), exactly-once idempotency (D5), F2 queue scheduling (D1/D2),
/// clinical routing (D3), and pharmacy validation/audit (D7).
/// </summary>
public sealed class SqliteClinicRepository : IClinicRepository, IDisposable
{
    private const string VisitSelectColumns = """
        queue_number, visit_id, ticket_code, patient_code, full_name, has_appointment,
        status, queue_entered_seq, pending_order_room, active_pending_order_id,
        has_done_audiometry, has_done_endoscopy, has_prescription,
        follow_up_order_room, follow_up_date, registered_at_utc,
        called_at_utc, completed_at_utc, routing_reason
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
        pragma.CommandText = "PRAGMA synchronous = FULL; PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            const string sql = """
                PRAGMA journal_mode = WAL;

                CREATE TABLE IF NOT EXISTS IdempotencyLogs (
                    client_request_id TEXT PRIMARY KEY,
                    action TEXT NOT NULL,
                    response_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Registrations (
                    queue_number INTEGER NOT NULL UNIQUE,
                    visit_id TEXT NOT NULL UNIQUE,
                    ticket_code TEXT NOT NULL DEFAULT '',
                    patient_code TEXT NOT NULL,
                    full_name TEXT NOT NULL,
                    has_appointment INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    queue_entered_seq INTEGER NOT NULL DEFAULT 0,
                    pending_order_room TEXT NULL,
                    active_pending_order_id TEXT NULL,
                    has_done_audiometry INTEGER NOT NULL DEFAULT 0,
                    has_done_endoscopy INTEGER NOT NULL DEFAULT 0,
                    has_prescription INTEGER NOT NULL DEFAULT 0,
                    follow_up_order_room TEXT NULL,
                    follow_up_date TEXT NULL,
                    registered_at_utc TEXT NOT NULL,
                    called_at_utc TEXT NULL,
                    completed_at_utc TEXT NULL,
                    routing_reason TEXT NULL
                );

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

                CREATE TABLE IF NOT EXISTS PendingOrders (
                    order_id TEXT PRIMARY KEY,
                    patient_code TEXT NOT NULL,
                    source_visit_id TEXT NULL,
                    consumed_visit_id TEXT NULL,
                    target_room TEXT NOT NULL,
                    follow_up_date TEXT NULL,
                    notes TEXT NULL,
                    status TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    completed_at_utc TEXT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_PendingOrders_PatientStatus
                    ON PendingOrders (patient_code, status);

                CREATE TABLE IF NOT EXISTS Prescriptions (
                    prescription_id TEXT PRIMARY KEY,
                    visit_id TEXT NOT NULL UNIQUE,
                    patient_code TEXT NOT NULL,
                    diagnosis TEXT NOT NULL,
                    medications TEXT NOT NULL,
                    notes TEXT NULL,
                    follow_up_order_room TEXT NULL,
                    follow_up_date TEXT NULL,
                    issued_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS ParaclinicalResults (
                    result_id TEXT PRIMARY KEY,
                    visit_id TEXT NOT NULL,
                    room_name TEXT NOT NULL,
                    result_summary TEXT NULL,
                    file_id TEXT NULL,
                    completed_at_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS FileMetadata (
                    file_id TEXT PRIMARY KEY,
                    request_id TEXT NOT NULL UNIQUE,
                    visit_id TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    file_category TEXT NOT NULL,
                    relative_path TEXT NOT NULL,
                    file_size INTEGER NOT NULL,
                    sha256 TEXT NOT NULL,
                    uploaded_at_utc TEXT NOT NULL
                );
                """;

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await EnsureRegistrationColumnsMigratedAsync(conn, cancellationToken).ConfigureAwait(false);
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

    public async Task<(RegisterPatientResult Result, bool IsDuplicate)> RegisterPatientIdempotentAsync(
        string clientRequestId,
        RegisterPatientPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientRequestId);
        ArgumentNullException.ThrowIfNull(payload);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // 1. Check idempotency cache inside the transaction (D5).
            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                RegisterPatientResult cached = JsonSerializer.Deserialize<RegisterPatientResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached idempotency payload could not be deserialized.");
                return (cached, true);
            }

            string trimmedCode = payload.PatientCode.Trim();
            string trimmedName = payload.FullName.Trim();

            // 2. Check pending orders from previous visits automatically (D3).
            string? effectivePendingRoom = payload.PendingOrderRoom;
            string? activePendingOrderId = null;
            bool fromPreviousVisitOrder = false;

            if (string.IsNullOrWhiteSpace(effectivePendingRoom))
            {
                (string? orderId, string? targetRoom) = await FindOldestPendingOrderAsync(conn, tx, trimmedCode, cancellationToken)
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

            // 3. Allocate unique queue number, typed ticket code (H-xxx / V-xxx), and queue entry sequence.
            int nextQueueNumber;
            await using (SqliteCommand maxCmd = conn.CreateCommand())
            {
                maxCmd.Transaction = tx;
                maxCmd.CommandText = "SELECT COALESCE(MAX(queue_number), 0) + 1 FROM Registrations;";
                nextQueueNumber = Convert.ToInt32(await maxCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            }

            (long queueEnteredSeq, int ticketSeq) = await AllocateRegistrationSequencesAsync(
                conn, tx, payload.HasAppointment, cancellationToken).ConfigureAwait(false);
            string ticketCode = QueueSchedulerRules.FormatTicketCode(payload.HasAppointment, ticketSeq);

            var now = DateTimeOffset.UtcNow;
            string visitId = $"V-{now:yyyyMMdd}-{nextQueueNumber:D4}";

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
                insertReg.Parameters.AddWithValue("$patientCode", trimmedCode);
                insertReg.Parameters.AddWithValue("$fullName", trimmedName);
                insertReg.Parameters.AddWithValue("$hasAppointment", payload.HasAppointment ? 1 : 0);
                insertReg.Parameters.AddWithValue("$status", initialStatus.ToString());
                insertReg.Parameters.AddWithValue("$queueEnteredSeq", queueEnteredSeq);
                insertReg.Parameters.AddWithValue("$pendingOrderRoom", (object?)canonicalPendingRoom ?? DBNull.Value);
                insertReg.Parameters.AddWithValue("$activePendingOrderId", (object?)activePendingOrderId ?? DBNull.Value);
                insertReg.Parameters.AddWithValue("$registeredAtUtc", now.ToString("O"));
                insertReg.Parameters.AddWithValue("$routingReason", routingReason);
                await insertReg.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (activePendingOrderId is not null)
            {
                await using SqliteCommand markOrder = conn.CreateCommand();
                markOrder.Transaction = tx;
                markOrder.CommandText = """
                    UPDATE PendingOrders
                    SET status = 'IN_PROGRESS', consumed_visit_id = $visitId
                    WHERE order_id = $orderId;
                    """;
                markOrder.Parameters.AddWithValue("$visitId", visitId);
                markOrder.Parameters.AddWithValue("$orderId", activePendingOrderId);
                await markOrder.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // 4. Compute exact 1-based position in the destination room queue.
            int positionInQueue = await ComputeVisitPositionInQueueAsync(conn, tx, visitId, initialStatus, cancellationToken)
                .ConfigureAwait(false);

            var result = new RegisterPatientResult(
                QueueNumber: nextQueueNumber,
                VisitId: visitId,
                PatientCode: trimmedCode,
                FullName: trimmedName,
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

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

            if (canonicalRoom == ClinicRooms.Room1)
            {
                List<VisitRecord> waitingRoom1 = await ReadVisitsByStatusesAsync(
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

                await using (SqliteCommand updateVisit = conn.CreateCommand())
                {
                    updateVisit.Transaction = tx;
                    updateVisit.CommandText = """
                        UPDATE Registrations
                        SET status = $status, called_at_utc = $calledAt
                        WHERE visit_id = $visitId;
                        """;
                    updateVisit.Parameters.AddWithValue("$status", PatientStatus.DANG_KHAM_P1.ToString());
                    updateVisit.Parameters.AddWithValue("$calledAt", now.ToString("O"));
                    updateVisit.Parameters.AddWithValue("$visitId", selection.Selected.VisitId);
                    await updateVisit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await UpdateSchedulerCursorAsync(conn, tx, selection.NextCursor, cancellationToken).ConfigureAwait(false);

                VisitRecord updatedRecord = selection.Selected with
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

                List<VisitRecord> waiting = await ReadVisitsByStatusesAsync(conn, tx, [roomStatus], cancellationToken)
                    .ConfigureAwait(false);

                VisitRecord? selected = QueueSchedulerRules.SelectNextFifo(waiting);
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
                    markCalled.Parameters.AddWithValue("$calledAt", now.ToString("O"));
                    markCalled.Parameters.AddWithValue("$visitId", selected.VisitId);
                    await markCalled.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                IReadOnlyList<ProjectedQueueItem> projected = QueueSchedulerRules.ProjectFifoQueue(waiting, canonicalRoom);
                int pos = projected.FirstOrDefault(x => x.Visit.VisitId == selected.VisitId)?.PositionInQueue ?? 1;

                VisitRecord updated = selected with { CalledAtUtc = now };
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                VisitTransitionResult cached = JsonSerializer.Deserialize<VisitTransitionResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached ORDER_PARACLINICAL payload could not be deserialized.");
                return WorkflowResult<VisitTransitionResult>.Success(cached, isDuplicate: true);
            }

            VisitRecord? visit = await ReadVisitByIdAsync(conn, tx, payload.VisitId.Trim(), cancellationToken).ConfigureAwait(false);
            if (visit is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(
                    ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám '{payload.VisitId}'.");
            }

            StateTransitionDecision decision = PatientStateMachine.ValidateOrderParaclinical(visit, payload.TargetRoom);
            if (!decision.Allowed)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(decision.ErrorCode!, decision.Reason);
            }

            PatientStatus targetStatus = decision.TargetStatus!.Value;
            long nextSeq = await AllocateQueueEnteredSeqAsync(conn, tx, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;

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

            int pos = await ComputeVisitPositionInQueueAsync(conn, tx, visit.VisitId, targetStatus, cancellationToken)
                .ConfigureAwait(false);

            VisitRecord updated = visit with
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
                Message: $"{decision.Reason} Vị trí trong hàng chờ: #{pos}.");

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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                VisitTransitionResult cached = JsonSerializer.Deserialize<VisitTransitionResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached COMPLETE_ROOM payload could not be deserialized.");
                return WorkflowResult<VisitTransitionResult>.Success(cached, isDuplicate: true);
            }

            VisitRecord? visit = await ReadVisitByIdAsync(conn, tx, payload.VisitId.Trim(), cancellationToken).ConfigureAwait(false);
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

            if (!string.IsNullOrWhiteSpace(visit.ActivePendingOrderId))
            {
                await using SqliteCommand completeOrder = conn.CreateCommand();
                completeOrder.Transaction = tx;
                completeOrder.CommandText = """
                    UPDATE PendingOrders
                    SET status = 'COMPLETED', completed_at_utc = $now
                    WHERE order_id = $orderId AND target_room = $room;
                    """;
                completeOrder.Parameters.AddWithValue("$now", now.ToString("O"));
                completeOrder.Parameters.AddWithValue("$orderId", visit.ActivePendingOrderId);
                completeOrder.Parameters.AddWithValue("$room", canonicalRoom);
                await completeOrder.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand insertResult = conn.CreateCommand())
            {
                insertResult.Transaction = tx;
                insertResult.CommandText = """
                    INSERT INTO ParaclinicalResults (result_id, visit_id, room_name, result_summary, file_id, completed_at_utc)
                    VALUES ($id, $visitId, $room, $summary, $fileId, $now);
                    """;
                insertResult.Parameters.AddWithValue("$id", $"PR-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}");
                insertResult.Parameters.AddWithValue("$visitId", visit.VisitId);
                insertResult.Parameters.AddWithValue("$room", canonicalRoom);
                insertResult.Parameters.AddWithValue("$summary", (object?)payload.ResultSummary ?? DBNull.Value);
                insertResult.Parameters.AddWithValue("$fileId", (object?)payload.FileId ?? DBNull.Value);
                insertResult.Parameters.AddWithValue("$now", now.ToString("O"));
                await insertResult.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            int posInRoom1 = await ComputeVisitPositionInQueueAsync(
                conn, tx, visit.VisitId, PatientStatus.DA_QUAY_LAI_P1, cancellationToken).ConfigureAwait(false);

            VisitRecord updated = visit with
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                VisitTransitionResult cached = JsonSerializer.Deserialize<VisitTransitionResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached ISSUE_PRESCRIPTION payload could not be deserialized.");
                return WorkflowResult<VisitTransitionResult>.Success(cached, isDuplicate: true);
            }

            VisitRecord? visit = await ReadVisitByIdAsync(conn, tx, payload.VisitId.Trim(), cancellationToken).ConfigureAwait(false);
            if (visit is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(
                    ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám '{payload.VisitId}'.");
            }

            StateTransitionDecision decision = PatientStateMachine.ValidateIssuePrescription(visit, payload.FollowUpOrderRoom);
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
            string prescriptionId = $"RX-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
            string? pendingOrderId = null;

            await using (SqliteCommand insertRx = conn.CreateCommand())
            {
                insertRx.Transaction = tx;
                insertRx.CommandText = """
                    INSERT INTO Prescriptions (
                        prescription_id, visit_id, patient_code, diagnosis, medications,
                        notes, follow_up_order_room, follow_up_date, issued_at_utc
                    )
                    VALUES (
                        $rxId, $visitId, $patientCode, $diagnosis, $medications,
                        $notes, $followUpRoom, $followUpDate, $now
                    );
                    """;
                insertRx.Parameters.AddWithValue("$rxId", prescriptionId);
                insertRx.Parameters.AddWithValue("$visitId", visit.VisitId);
                insertRx.Parameters.AddWithValue("$patientCode", visit.PatientCode);
                insertRx.Parameters.AddWithValue("$diagnosis", payload.Diagnosis.Trim());
                insertRx.Parameters.AddWithValue("$medications", payload.Medications.Trim());
                insertRx.Parameters.AddWithValue("$notes", (object?)payload.Notes ?? DBNull.Value);
                insertRx.Parameters.AddWithValue("$followUpRoom", (object?)canonicalFollowUp ?? DBNull.Value);
                insertRx.Parameters.AddWithValue("$followUpDate", (object?)payload.FollowUpDate ?? DBNull.Value);
                insertRx.Parameters.AddWithValue("$now", now.ToString("O"));
                await insertRx.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (canonicalFollowUp is not null)
            {
                pendingOrderId = $"PO-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
                await using SqliteCommand insertPo = conn.CreateCommand();
                insertPo.Transaction = tx;
                insertPo.CommandText = """
                    INSERT INTO PendingOrders (
                        order_id, patient_code, source_visit_id, consumed_visit_id,
                        target_room, follow_up_date, notes, status, created_at_utc
                    )
                    VALUES (
                        $orderId, $patientCode, $sourceVisitId, NULL,
                        $targetRoom, $followUpDate, $notes, 'PENDING', $now
                    );
                    """;
                insertPo.Parameters.AddWithValue("$orderId", pendingOrderId);
                insertPo.Parameters.AddWithValue("$patientCode", visit.PatientCode);
                insertPo.Parameters.AddWithValue("$sourceVisitId", visit.VisitId);
                insertPo.Parameters.AddWithValue("$targetRoom", canonicalFollowUp);
                insertPo.Parameters.AddWithValue("$followUpDate", (object?)payload.FollowUpDate ?? DBNull.Value);
                insertPo.Parameters.AddWithValue("$notes", (object?)payload.Notes ?? DBNull.Value);
                insertPo.Parameters.AddWithValue("$now", now.ToString("O"));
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

            int posInPharmacy = await ComputeVisitPositionInQueueAsync(
                conn, tx, visit.VisitId, PatientStatus.CHO_QUAY_THUOC, cancellationToken).ConfigureAwait(false);

            VisitRecord updated = visit with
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                VisitTransitionResult cached = JsonSerializer.Deserialize<VisitTransitionResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached DISPENSE_MEDICINE payload could not be deserialized.");
                return WorkflowResult<VisitTransitionResult>.Success(cached, isDuplicate: true);
            }

            VisitRecord? visit = await ReadVisitByIdAsync(conn, tx, payload.VisitId.Trim(), cancellationToken).ConfigureAwait(false);
            if (visit is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(
                    ProtocolErrorCodes.NotFound,
                    $"Không tìm thấy lượt khám '{payload.VisitId}'.");
            }

            StateTransitionDecision decision = PatientStateMachine.ValidateDispenseMedicine(visit);
            if (!decision.Allowed)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return WorkflowResult<VisitTransitionResult>.Failure(decision.ErrorCode!, decision.Reason);
            }

            var now = DateTimeOffset.UtcNow;
            await using (SqliteCommand updateVisit = conn.CreateCommand())
            {
                updateVisit.Transaction = tx;
                updateVisit.CommandText = """
                    UPDATE Registrations
                    SET status = $status, completed_at_utc = $now
                    WHERE visit_id = $visitId;
                    """;
                updateVisit.Parameters.AddWithValue("$status", PatientStatus.HOAN_TAT.ToString());
                updateVisit.Parameters.AddWithValue("$now", now.ToString("O"));
                updateVisit.Parameters.AddWithValue("$visitId", visit.VisitId);
                await updateVisit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            VisitRecord updated = visit with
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

    public async Task<WorkflowResult<PendingOrderResult>> CreatePendingOrderAsync(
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
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            string? cachedJson = await LookupIdempotencyAsync(conn, tx, clientRequestId, cancellationToken).ConfigureAwait(false);
            if (cachedJson is not null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                PendingOrderResult cached = JsonSerializer.Deserialize<PendingOrderResult>(cachedJson, FrameCodec.JsonOptions)
                    ?? throw new InvalidDataException("Cached CREATE_PENDING_ORDER payload could not be deserialized.");
                return WorkflowResult<PendingOrderResult>.Success(cached, isDuplicate: true);
            }

            var now = DateTimeOffset.UtcNow;
            string orderId = $"PO-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
            string patientCode = payload.PatientCode.Trim();

            await using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO PendingOrders (
                        order_id, patient_code, source_visit_id, consumed_visit_id,
                        target_room, follow_up_date, notes, status, created_at_utc
                    )
                    VALUES (
                        $orderId, $patientCode, $sourceVisitId, NULL,
                        $targetRoom, $followUpDate, $notes, 'PENDING', $now
                    );
                    """;
                cmd.Parameters.AddWithValue("$orderId", orderId);
                cmd.Parameters.AddWithValue("$patientCode", patientCode);
                cmd.Parameters.AddWithValue("$sourceVisitId", (object?)payload.SourceVisitId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$targetRoom", canonicalRoom!);
                cmd.Parameters.AddWithValue("$followUpDate", (object?)payload.FollowUpDate ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$notes", (object?)payload.Notes ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$now", now.ToString("O"));
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var result = new PendingOrderResult(
                OrderId: orderId,
                PatientCode: patientCode,
                TargetRoom: canonicalRoom!,
                Status: "PENDING",
                FollowUpDate: payload.FollowUpDate,
                SourceVisitId: payload.SourceVisitId,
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

    public async Task<QueueSnapshotResult> GetQueueSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        SchedulerCursor cursor = await ReadSchedulerCursorAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        List<VisitRecord> allRecords = await ReadAllVisitsAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        List<VisitRecord> waitingP1 = allRecords
            .Where(v => v.Status is PatientStatus.CHO_PHONG_1 or PatientStatus.DA_QUAY_LAI_P1)
            .ToList();
        IReadOnlyList<ProjectedQueueItem> projectedP1 = QueueSchedulerRules.ProjectRoom1Queue(waitingP1, cursor);

        List<QueueEntryDto> activeP1 = allRecords
            .Where(v => v.Status == PatientStatus.DANG_KHAM_P1)
            .OrderBy(v => v.CalledAtUtc ?? v.RegisteredAtUtc)
            .ThenBy(v => v.QueueNumber)
            .Select(v => v.ToDto(0, QueueLanes.Active))
            .ToList();

        List<VisitRecord> waitingP2 = allRecords.Where(v => v.Status == PatientStatus.CHO_PHONG_2).ToList();
        IReadOnlyList<ProjectedQueueItem> projectedP2 = QueueSchedulerRules.ProjectFifoQueue(waitingP2, ClinicRooms.Room2);

        List<VisitRecord> waitingP3 = allRecords.Where(v => v.Status == PatientStatus.CHO_PHONG_3).ToList();
        IReadOnlyList<ProjectedQueueItem> projectedP3 = QueueSchedulerRules.ProjectFifoQueue(waitingP3, ClinicRooms.Room3);

        List<VisitRecord> waitingP4 = allRecords.Where(v => v.Status == PatientStatus.CHO_QUAY_THUOC).ToList();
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

        QueueSnapshotResult snapshot = await GetQueueSnapshotAsync(cancellationToken).ConfigureAwait(false);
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

    public async Task<SessionSummaryResult> GetSessionSummaryAsync(CancellationToken cancellationToken = default)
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
            cmd.CommandText = $"SELECT {VisitSelectColumns} FROM Registrations ORDER BY queue_number ASC;";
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

                VisitRecord visit = MapVisitRecord(reader, parsedStatus);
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

    private static async Task<(string? OrderId, string? TargetRoom)> FindOldestPendingOrderAsync(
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
            WHERE LOWER(patient_code) = LOWER($code) AND status = 'PENDING'
            ORDER BY created_at_utc ASC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$code", patientCode);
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
        await using (SqliteCommand update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = hasAppointment
                ? """
                  UPDATE SchedulerState
                  SET next_queue_entered_seq = next_queue_entered_seq + 1,
                      next_appointed_ticket_seq = next_appointed_ticket_seq + 1
                  WHERE id = 1;
                  """
                : """
                  UPDATE SchedulerState
                  SET next_queue_entered_seq = next_queue_entered_seq + 1,
                      next_walkin_ticket_seq = next_walkin_ticket_seq + 1
                  WHERE id = 1;
                  """;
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
            List<VisitRecord> waitingP1 = await ReadVisitsByStatusesAsync(
                conn, tx, [PatientStatus.CHO_PHONG_1, PatientStatus.DA_QUAY_LAI_P1], cancellationToken).ConfigureAwait(false);
            IReadOnlyList<ProjectedQueueItem> projected = QueueSchedulerRules.ProjectRoom1Queue(waitingP1, cursor);
            return projected.FirstOrDefault(x => x.Visit.VisitId == visitId)?.PositionInQueue ?? 0;
        }

        if (status is PatientStatus.CHO_PHONG_2 or PatientStatus.CHO_PHONG_3 or PatientStatus.CHO_QUAY_THUOC)
        {
            string room = PatientStatusMetadata.GetRoomName(status) ?? ClinicRooms.Room2;
            List<VisitRecord> waiting = await ReadVisitsByStatusesAsync(conn, tx, [status], cancellationToken).ConfigureAwait(false);
            IReadOnlyList<ProjectedQueueItem> projected = QueueSchedulerRules.ProjectFifoQueue(waiting, room);
            return projected.FirstOrDefault(x => x.Visit.VisitId == visitId)?.PositionInQueue ?? 0;
        }

        return 0;
    }

    private static async Task<VisitRecord?> ReadVisitByIdAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string visitId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {VisitSelectColumns} FROM Registrations WHERE visit_id = $visitId LIMIT 1;";
        cmd.Parameters.AddWithValue("$visitId", visitId);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return MapVisitRecord(reader, Enum.Parse<PatientStatus>(reader.GetString(6), ignoreCase: false));
    }

    private static async Task<List<VisitRecord>> ReadVisitsByStatusesAsync(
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
            SELECT {VisitSelectColumns}
            FROM Registrations
            WHERE status IN ({string.Join(", ", paramNames)})
            ORDER BY queue_entered_seq ASC, queue_number ASC;
            """;

        var list = new List<VisitRecord>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(MapVisitRecord(reader, Enum.Parse<PatientStatus>(reader.GetString(6), ignoreCase: false)));
        }

        return list;
    }

    private static async Task<List<VisitRecord>> ReadAllVisitsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {VisitSelectColumns} FROM Registrations ORDER BY queue_number ASC;";

        var list = new List<VisitRecord>();
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(MapVisitRecord(reader, Enum.Parse<PatientStatus>(reader.GetString(6), ignoreCase: false)));
        }

        return list;
    }

    private static VisitRecord MapVisitRecord(SqliteDataReader reader, PatientStatus status)
    {
        int queueNumber = reader.GetInt32(0);
        bool hasAppointment = reader.GetInt32(5) != 0;
        string rawTicket = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
        string ticketCode = string.IsNullOrWhiteSpace(rawTicket)
            ? QueueSchedulerRules.FormatTicketCode(hasAppointment, queueNumber)
            : rawTicket;

        return new VisitRecord(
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
            RegisteredAtUtc: DateTimeOffset.Parse(reader.GetString(15), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            CalledAtUtc: reader.IsDBNull(16)
                ? null
                : DateTimeOffset.Parse(reader.GetString(16), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            CompletedAtUtc: reader.IsDBNull(17)
                ? null
                : DateTimeOffset.Parse(reader.GetString(17), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            RoutingReason: reader.IsDBNull(18) ? null : reader.GetString(18));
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
            UploadedAtUtc: DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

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

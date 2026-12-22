using EntClinic.Protocol;
using EntClinic.Server.Database;
using EntClinic.Server.Scheduling;

namespace EntClinic.Server;

/// <summary>
/// Persistence boundary shared between F1 (TCP server core), F2 (queue scheduler &amp; state machine),
/// F3 (database schema &amp; crash recovery), and F4/F5 clients.
/// </summary>
public interface IClinicRepository
{
    // ------------------------------------------------------------------
    // F1 core contract (preserved unchanged)
    // ------------------------------------------------------------------

    /// <summary>Initializes database schema, ensures WAL/FULL durability settings, and backfills legacy registrations.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically registers a patient with idempotency protection keyed by <paramref name="clientRequestId"/>.
    /// Automatically checks pending paraclinical orders from prior visits (D3) and allocates a unique queue number
    /// plus typed ticket code (H-xxx / V-xxx) and exact queue position.
    /// </summary>
    Task<(RegisterPatientResult Result, bool IsDuplicate)> RegisterPatientIdempotentAsync(
        string clientRequestId,
        RegisterPatientPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>Looks up a previously cached response payload for any idempotent command key.</summary>
    Task<string?> GetIdempotencyResponseJsonAsync(string clientRequestId, CancellationToken cancellationToken = default);

    /// <summary>Persists metadata of a verified uploaded medical file.</summary>
    Task SaveFileMetadataAsync(FileUploadResult metadata, CancellationToken cancellationToken = default);

    /// <summary>Retrieves persisted metadata for a previously uploaded file by its identifier.</summary>
    Task<FileUploadResult?> GetFileMetadataAsync(string fileId, CancellationToken cancellationToken = default);

    /// <summary>Retrieves persisted metadata for a previously uploaded file by its idempotency requestId.</summary>
    Task<FileUploadResult?> GetFileMetadataByRequestIdAsync(string requestId, CancellationToken cancellationToken = default);

    /// <summary>Returns the total number of persisted registrations (useful for D5/D7 verification).</summary>
    Task<int> CountRegistrationsAsync(CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // F2 Queue Scheduling, State Machine & Clinical Routing Operations
    // ------------------------------------------------------------------

    /// <summary>
    /// Atomically selects and calls the next patient for <paramref name="roomName"/> using F2 scheduling laws
    /// (Room 1: 1R:1N + 2H:1V; Rooms 2/3/4: FIFO) and persists scheduler cursor changes (D1, D2, D4).
    /// </summary>
    Task<WorkflowResult<CallNextResult>> CallNextAsync(
        string clientRequestId,
        string roomName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates and executes a Room 1 paraclinical order (Room 2 Audiometry or Room 3 Endoscopy),
    /// rejecting duplicate orders within the same visit (D2, D3).
    /// </summary>
    Task<WorkflowResult<VisitTransitionResult>> OrderParaclinicalAsync(
        string clientRequestId,
        OrderParaclinicalPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks Room 2 (Audiometry) or Room 3 (Endoscopy) complete and returns the patient to Room 1's
    /// returning lane (<see cref="PatientStatus.DA_QUAY_LAI_P1"/>), computing their exact new position (D2, D3).
    /// </summary>
    Task<WorkflowResult<VisitTransitionResult>> CompleteRoomAsync(
        string clientRequestId,
        CompleteRoomPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Issues a prescription from Room 1 (optionally creating a follow-up pending order for the next visit)
    /// and transitions the patient to <see cref="PatientStatus.CHO_QUAY_THUOC"/> (D3, D7).
    /// </summary>
    Task<WorkflowResult<VisitTransitionResult>> IssuePrescriptionAsync(
        string clientRequestId,
        IssuePrescriptionPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Dispenses medicine at Pharmacy (Room 4) and completes the visit (<see cref="PatientStatus.HOAN_TAT"/>),
    /// rejecting patients who do not have a prescription with a clear reason (D7).
    /// </summary>
    Task<WorkflowResult<VisitTransitionResult>> DispenseMedicineAsync(
        string clientRequestId,
        DispenseMedicinePayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>Idempotently creates a pending follow-up paraclinical order for a patient's next visit (D3).</summary>
    Task<WorkflowResult<PendingOrderResult>> CreatePendingOrderIdempotentAsync(
        string clientRequestId,
        CreatePendingOrderPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>Returns a consistent live snapshot of all 4 clinic rooms, exact F2 positions, and scheduler state (D1, D2, D4).</summary>
    Task<QueueSnapshotResult> GetClinicQueueSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the exact current room queue position and explanation for a visit or patient code (D2).</summary>
    Task<PatientPositionResult> GetPatientPositionAsync(
        GetPatientPositionPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>Returns end-of-session status counts and state-machine consistency audit for TCP clients (D7).</summary>
    Task<SessionSummaryResult> GetWorkflowSessionSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>Searches existing patients and surfaces any pending follow-up orders for ReceptionForm (D3 / F4).</summary>
    Task<SearchPatientsResult> SearchPatientsAsync(
        string query,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // F3 extensions: durable queue & crash recovery (D4)
    // ------------------------------------------------------------------

    /// <summary>Returns a patient profile by code, or <c>null</c> if absent.</summary>
    Task<PatientRecord?> GetPatientAsync(string patientCode, CancellationToken cancellationToken = default);

    /// <summary>Returns a visit header by identifier, or <c>null</c> if absent.</summary>
    Task<VisitRecord?> GetVisitAsync(string visitId, CancellationToken cancellationToken = default);

    /// <summary>Returns durable queue entries ordered by <c>(priority, sort_order, sequence)</c>.</summary>
    Task<IReadOnlyList<QueueEntryRecord>> GetQueueSnapshotAsync(
        string? roomName = null,
        bool includeCompleted = false,
        CancellationToken cancellationToken = default);

    /// <summary>Returns all non-<see cref="PatientStatus.HOAN_TAT"/> queue entries for startup crash recovery (D4).</summary>
    Task<IReadOnlyList<QueueEntryRecord>> GetRecoverableEntriesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically updates a visit's status and its durable queue position (<c>priority</c>, <c>sort_order</c>, <c>is_returned</c>, <c>waiting_turns</c>).
    /// Preserves <c>queue_number</c> and <c>sequence</c>.
    /// </summary>
    Task<bool> UpdateQueuePositionAsync(
        string visitId,
        string roomName,
        PatientStatus status,
        int priority,
        double sortOrder,
        bool isReturned,
        int waitingTurns,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // F3 extensions: diagnostic orders & prescriptions (D3, D7)
    // ------------------------------------------------------------------

    /// <summary>
    /// Creates a diagnostic order (<c>AUDIOMETRY</c> or <c>ENDOSCOPY</c>).
    /// Rejects duplicate non-cancelled orders of the same type within the same visit (D3).
    /// </summary>
    Task<CreateOrderResult> CreatePendingOrderAsync(
        string visitId,
        string patientCode,
        string orderType,
        string targetRoom,
        bool isForNextVisit = false,
        string? notes = null,
        CancellationToken cancellationToken = default);

    /// <summary>Lists diagnostic orders belonging to a patient.</summary>
    Task<IReadOnlyList<PendingOrderRecord>> GetPendingOrdersForPatientAsync(
        string patientCode,
        bool onlyPending = true,
        CancellationToken cancellationToken = default);

    /// <summary>Lists diagnostic orders created during or completed in a visit.</summary>
    Task<IReadOnlyList<PendingOrderRecord>> GetPendingOrdersForVisitAsync(
        string visitId,
        CancellationToken cancellationToken = default);

    /// <summary>Marks a pending order as completed in <paramref name="completedInVisitId"/>.</summary>
    Task<bool> CompletePendingOrderAsync(
        string orderId,
        string completedInVisitId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or saves a prescription for a visit and transitions the visit to <see cref="PatientStatus.CHO_QUAY_THUOC"/>.</summary>
    Task<PrescriptionRecord> SavePrescriptionAsync(
        string visitId,
        string patientCode,
        string diagnosis,
        string medicationsJson,
        string? notes = null,
        DateOnly? followUpDate = null,
        CancellationToken cancellationToken = default);

    /// <summary>Gets the prescription for a visit, if one exists.</summary>
    Task<PrescriptionRecord?> GetPrescriptionByVisitAsync(
        string visitId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically dispenses medication at Pharmacy (P4 / D7).
    /// Rejects visits that have no prescription or were already dispensed; otherwise transitions status to <see cref="PatientStatus.HOAN_TAT"/>.
    /// </summary>
    Task<DispenseMedicationResult> MarkPrescriptionDispensedAsync(
        string visitId,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // F3 extensions: medical results & multi-visit history (D6)
    // ------------------------------------------------------------------

    /// <summary>Persists an endoscopy result linked to a visit and verified image metadata.</summary>
    Task<EndoscopyResultRecord> SaveEndoscopyResultAsync(
        string visitId,
        string patientCode,
        string? fileId,
        string filePath,
        string sha256,
        string description,
        DateTimeOffset? performedAtUtc = null,
        CancellationToken cancellationToken = default);

    /// <summary>Persists an audiometry result linked to a visit and verified image metadata.</summary>
    Task<AudiometryResultRecord> SaveAudiometryResultAsync(
        string visitId,
        string patientCode,
        string? fileId,
        string filePath,
        string sha256,
        string description,
        DateTimeOffset? performedAtUtc = null,
        CancellationToken cancellationToken = default);

    /// <summary>Loads full multi-visit patient history for Doctor Room 1 (D6).</summary>
    Task<PatientHistorySnapshot?> GetPatientHistoryAsync(
        string patientCode,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // F3 extensions: D5 & D7 verification / audit queries
    // ------------------------------------------------------------------

    /// <summary>Checks for any duplicate <c>queue_number</c> values across persistent tables (D5).</summary>
    Task<IReadOnlyList<DuplicateQueueEntry>> CheckDuplicateQueueNumbersAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Builds an end-of-session reconciliation summary for D7 (F3 SQL audit model).</summary>
    Task<SessionSummaryReport> GetSessionSummaryAsync(
        CancellationToken cancellationToken = default);
}

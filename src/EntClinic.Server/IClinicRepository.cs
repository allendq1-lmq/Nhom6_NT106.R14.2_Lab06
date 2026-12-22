using EntClinic.Protocol;
using EntClinic.Server.Scheduling;

namespace EntClinic.Server;

/// <summary>
/// Persistence boundary shared between F1 (TCP server core), F2 (queue scheduler &amp; state machine),
/// and F3 (database schema &amp; crash recovery).
/// </summary>
public interface IClinicRepository
{
    /// <summary>Initializes database schema and ensures WAL durability settings.</summary>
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

    // -------------------------------------------------------------------------
    // F2 Queue Scheduling, State Machine & Clinical Routing Operations
    // -------------------------------------------------------------------------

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

    /// <summary>Creates a pending follow-up paraclinical order for a patient's next visit (D3).</summary>
    Task<WorkflowResult<PendingOrderResult>> CreatePendingOrderAsync(
        string clientRequestId,
        CreatePendingOrderPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>Returns a consistent live snapshot of all 4 clinic rooms, exact positions, and scheduler state (D1, D2, D4).</summary>
    Task<QueueSnapshotResult> GetQueueSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the exact current room queue position and explanation for a visit or patient code (D2).</summary>
    Task<PatientPositionResult> GetPatientPositionAsync(
        GetPatientPositionPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>Returns end-of-session status counts and state-machine consistency audit (D7).</summary>
    Task<SessionSummaryResult> GetSessionSummaryAsync(CancellationToken cancellationToken = default);
}

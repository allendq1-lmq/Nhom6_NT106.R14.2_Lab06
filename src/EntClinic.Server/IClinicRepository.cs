using EntClinic.Protocol;
using EntClinic.Server.Database;

namespace EntClinic.Server;

/// <summary>
/// Persistence boundary shared between F1 (TCP server core), F2 (queue scheduler), and F3 (database schema &amp; crash recovery).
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
    /// Repeated calls with the same key return the exact original registration result without allocating a new queue number.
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

    /// <summary>Builds an end-of-session reconciliation summary for D7.</summary>
    Task<SessionSummaryReport> GetSessionSummaryAsync(
        CancellationToken cancellationToken = default);
}

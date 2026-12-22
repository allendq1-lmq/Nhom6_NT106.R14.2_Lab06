using EntClinic.Protocol;

namespace EntClinic.Server.Database;

/// <summary>Persistent patient profile stored in the <c>Patients</c> table.</summary>
public sealed record PatientRecord(
    string PatientCode,
    string FullName,
    string? DateOfBirth,
    string? Phone,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

/// <summary>Persistent visit header stored in the <c>Visits</c> table.</summary>
public sealed record VisitRecord(
    string VisitId,
    int QueueNumber,
    string PatientCode,
    string FullName,
    bool HasAppointment,
    PatientStatus Status,
    string? PendingOrderRoom,
    DateTimeOffset RegisteredAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? CompletedAtUtc);

/// <summary>
/// Durable queue placement row stored in the <c>QueueEntries</c> table.
/// Ordering by <c>(Priority, SortOrder, Sequence)</c> guarantees exact crash recovery (D4).
/// </summary>
public sealed record QueueEntryRecord(
    string EntryId,
    string VisitId,
    int QueueNumber,
    string PatientCode,
    string FullName,
    bool HasAppointment,
    string RoomName,
    PatientStatus Status,
    int Priority,
    double SortOrder,
    long Sequence,
    bool IsReturned,
    int WaitingTurns,
    DateTimeOffset EnqueuedAtUtc,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Diagnostic order stored in the <c>PendingOrders</c> table (D3).
/// Supports both same-visit orders and follow-up orders for the next visit.
/// </summary>
public sealed record PendingOrderRecord(
    string OrderId,
    string VisitId,
    string PatientCode,
    string OrderType,
    string TargetRoom,
    string Status,
    bool IsForNextVisit,
    string? CompletedInVisitId,
    string? Notes,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc);

/// <summary>Prescription stored in the <c>Prescriptions</c> table (D6/D7).</summary>
public sealed record PrescriptionRecord(
    string PrescriptionId,
    string VisitId,
    string PatientCode,
    string Diagnosis,
    string MedicationsJson,
    string? Notes,
    DateOnly? FollowUpDate,
    bool Dispensed,
    DateTimeOffset? DispensedAtUtc,
    DateTimeOffset CreatedAtUtc);

/// <summary>Endoscopy result metadata linked to a visit and uploaded file (D6).</summary>
public sealed record EndoscopyResultRecord(
    string ResultId,
    string VisitId,
    string PatientCode,
    string? FileId,
    string FilePath,
    string Sha256,
    string Description,
    DateTimeOffset PerformedAtUtc);

/// <summary>Audiometry result metadata linked to a visit and uploaded file (D6).</summary>
public sealed record AudiometryResultRecord(
    string ResultId,
    string VisitId,
    string PatientCode,
    string? FileId,
    string FilePath,
    string Sha256,
    string Description,
    DateTimeOffset PerformedAtUtc);

/// <summary>Full multi-visit patient history bundle for Doctor Room 1 (D6).</summary>
public sealed record PatientHistorySnapshot(
    PatientRecord Patient,
    IReadOnlyList<VisitRecord> Visits,
    IReadOnlyList<PrescriptionRecord> Prescriptions,
    IReadOnlyList<EndoscopyResultRecord> EndoscopyResults,
    IReadOnlyList<AudiometryResultRecord> AudiometryResults,
    IReadOnlyList<PendingOrderRecord> PendingOrders);

/// <summary>Result of checking duplicate queue numbers across persistent storage (D5).</summary>
public sealed record DuplicateQueueEntry(
    int QueueNumber,
    int OccurrenceCount);

/// <summary>Count of patients/visits in a specific status.</summary>
public sealed record StatusCountEntry(
    string Status,
    int Count);

/// <summary>
/// End-of-session verification report for D7 (reconciliation and dead-end state detection).
/// </summary>
public sealed record SessionSummaryReport(
    int TotalRegistrations,
    int TotalVisits,
    int TotalQueueEntries,
    int TotalIdempotencyLogs,
    int DuplicateQueueNumberCount,
    int InvalidStatusCount,
    int StuckWaitingCount,
    int PrescriptionsWithoutDispenseCount,
    IReadOnlyList<StatusCountEntry> StatusBreakdown,
    DateTimeOffset GeneratedAtUtc);

/// <summary>Startup crash-recovery report produced by <see cref="QueueRecoveryService"/> (D4).</summary>
public sealed record QueueRecoveryReport(
    int TotalActiveEntries,
    int TotalCompletedEntries,
    int DuplicateQueueNumberCount,
    IReadOnlyList<StatusCountEntry> ActiveStatusBreakdown,
    IReadOnlyList<QueueEntryRecord> RecoveredActiveQueue,
    DateTimeOffset RecoveredAtUtc);

/// <summary>Result of attempting to create a pending diagnostic order.</summary>
public sealed record CreateOrderResult(
    bool Succeeded,
    PendingOrderRecord? Order = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>Result of attempting to dispense medication at Pharmacy (P4 / D7).</summary>
public sealed record DispenseMedicationResult(
    bool Succeeded,
    PrescriptionRecord? Prescription = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>Standardized constants for diagnostic order types, target rooms, and statuses.</summary>
public static class ClinicDbConstants
{
    public const string Room1 = "PHONG_1";
    public const string Room2 = "PHONG_2";
    public const string Room3 = "PHONG_3";
    public const string Pharmacy = "PHONG_4";

    public const string OrderTypeAudiometry = "AUDIOMETRY";
    public const string OrderTypeEndoscopy = "ENDOSCOPY";

    public const string OrderStatusPending = "PENDING";
    public const string OrderStatusInProgress = "IN_PROGRESS";
    public const string OrderStatusCompleted = "COMPLETED";
    public const string OrderStatusCancelled = "CANCELLED";

    public const string ErrDuplicateOrder = "DUPLICATE_ORDER";
    public const string ErrInvalidOrder = "INVALID_ORDER";
    public const string ErrNoPrescription = "NO_PRESCRIPTION";
    public const string ErrAlreadyDispensed = "ALREADY_DISPENSED";
    public const string ErrVisitNotFound = "VISIT_NOT_FOUND";

    /// <summary>Maps a <see cref="PatientStatus"/> to its canonical clinic room name.</summary>
    public static string MapStatusToRoom(PatientStatus status) => status switch
    {
        PatientStatus.CHO_PHONG_1 or PatientStatus.DANG_KHAM_P1 or PatientStatus.DA_QUAY_LAI_P1 => Room1,
        PatientStatus.CHO_PHONG_2 => Room2,
        PatientStatus.CHO_PHONG_3 => Room3,
        PatientStatus.CHO_QUAY_THUOC or PatientStatus.HOAN_TAT => Pharmacy,
        _ => Room1
    };

    /// <summary>Maps an order room alias (<c>P2</c>/<c>PHONG_2</c>/<c>P3</c>/<c>PHONG_3</c>) to canonical room and order type.</summary>
    public static (string Room, string OrderType)? NormalizeDiagnosticRoom(string? room) =>
        room?.Trim().ToUpperInvariant() switch
        {
            "PHONG_2" or "P2" or "AUDIOMETRY" => (Room2, OrderTypeAudiometry),
            "PHONG_3" or "P3" or "ENDOSCOPY" => (Room3, OrderTypeEndoscopy),
            _ => null
        };
}

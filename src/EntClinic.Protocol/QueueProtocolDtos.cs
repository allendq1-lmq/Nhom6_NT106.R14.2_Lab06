namespace EntClinic.Protocol;

/// <summary>Canonical room identifiers shared across F1-F5 for ENT Clinic (De B).</summary>
public static class ClinicRooms
{
    public const string Room1 = "PHONG_1";
    public const string Room2 = "PHONG_2";
    public const string Room3 = "PHONG_3";
    public const string Room4 = "PHONG_4";

    /// <summary>
    /// Normalizes common room aliases (e.g., P1, P2, P3, P4, QUAY_THUOC, AUDIOMETRY, ENDOSCOPY)
    /// into canonical identifiers (<c>PHONG_1</c> .. <c>PHONG_4</c>). Returns <c>null</c> if unrecognized.
    /// </summary>
    public static string? Normalize(string? room)
    {
        if (string.IsNullOrWhiteSpace(room))
        {
            return null;
        }

        return room.Trim().ToUpperInvariant() switch
        {
            "PHONG_1" or "P1" or "ROOM_1" or "ROOM-1" or "KHAM" => Room1,
            "PHONG_2" or "P2" or "ROOM_2" or "ROOM-2" or "AUDIOMETRY" or "THINH_LUC" or "DO_THINH_LUC" => Room2,
            "PHONG_3" or "P3" or "ROOM_3" or "ROOM-3" or "ENDOSCOPY" or "NOI_SOI" => Room3,
            "PHONG_4" or "P4" or "ROOM_4" or "ROOM-4" or "PHARMACY" or "QUAY_THUOC" => Room4,
            _ => null
        };
    }

    public static bool IsParaclinicalRoom(string? canonicalRoom) =>
        canonicalRoom is Room2 or Room3;

    public static string GetDisplayName(string? canonicalRoom) => canonicalRoom switch
    {
        Room1 => "Phòng 1 (Khám Tai Mũi Họng)",
        Room2 => "Phòng 2 (Đo thính lực)",
        Room3 => "Phòng 3 (Nội soi)",
        Room4 => "Phòng 4 (Quầy thuốc)",
        _ => canonicalRoom ?? "Không xác định"
    };
}

/// <summary>Logical waiting lanes used by the F2 Room 1 scheduling algorithm.</summary>
public static class QueueLanes
{
    public const string Returned = "RETURNED";
    public const string Appointed = "APPOINTED";
    public const string WalkIn = "WALK_IN";
    public const string Fifo = "FIFO";
    public const string Active = "ACTIVE";
    public const string Completed = "COMPLETED";
}

/// <summary>Human-readable Vietnamese metadata for <see cref="PatientStatus"/> values.</summary>
public static class PatientStatusMetadata
{
    public static string GetDisplayName(PatientStatus status) => status switch
    {
        PatientStatus.CHO_PHONG_1 => "Chờ khám Phòng 1",
        PatientStatus.DANG_KHAM_P1 => "Đang khám tại Phòng 1",
        PatientStatus.CHO_PHONG_2 => "Chờ đo thính lực (Phòng 2)",
        PatientStatus.CHO_PHONG_3 => "Chờ nội soi (Phòng 3)",
        PatientStatus.DA_QUAY_LAI_P1 => "Đã quay lại chờ Phòng 1",
        PatientStatus.CHO_QUAY_THUOC => "Mời đến lấy thuốc (Quầy thuốc)",
        PatientStatus.HOAN_TAT => "Hoàn tất",
        _ => status.ToString()
    };

    public static string? GetRoomName(PatientStatus status) => status switch
    {
        PatientStatus.CHO_PHONG_1 or PatientStatus.DANG_KHAM_P1 or PatientStatus.DA_QUAY_LAI_P1 => ClinicRooms.Room1,
        PatientStatus.CHO_PHONG_2 => ClinicRooms.Room2,
        PatientStatus.CHO_PHONG_3 => ClinicRooms.Room3,
        PatientStatus.CHO_QUAY_THUOC => ClinicRooms.Room4,
        _ => null
    };
}

/// <summary>Snapshot of the persisted F2 Room 1 scheduler cursor and numerical fairness guarantees.</summary>
public sealed record SchedulerStateDto(
    bool PreferReturnedNext,
    int ConsecutiveAppointedCalled,
    int AppointedPerWalkInRatio = 2,
    int ReturnedPerNewRatio = 1,
    int MaxWalkInWaitWithoutReturns = 2,
    int MaxWalkInWaitWithReturns = 5,
    int MaxNewWaitWithReturns = 1,
    int MaxFirstReturnWait = 1);

/// <summary>Detailed queue entry representation shared across Reception, P1, P2, P3, and P4.</summary>
public sealed record QueueEntryDto(
    string VisitId,
    int QueueNumber,
    string TicketCode,
    string PatientCode,
    string FullName,
    bool HasAppointment,
    PatientStatus Status,
    string StatusDisplay,
    string? RoomName,
    int PositionInQueue,
    string Lane,
    bool HasDoneAudiometry,
    bool HasDoneEndoscopy,
    bool HasPrescription,
    string? FollowUpOrderRoom,
    string? FollowUpDate,
    DateTimeOffset RegisteredAtUtc,
    long QueueEnteredSeq,
    DateTimeOffset? CalledAtUtc,
    string? RoutingReason);

/// <summary>Queue state for a single clinic room.</summary>
public sealed record RoomQueueDto(
    string RoomName,
    string RoomDisplayName,
    IReadOnlyList<QueueEntryDto> ActivePatients,
    IReadOnlyList<QueueEntryDto> WaitingQueue,
    int WaitingCount);

/// <summary>Response payload for <see cref="ProtocolActions.GetQueueSnapshot"/>.</summary>
public sealed record QueueSnapshotResult(
    DateTimeOffset GeneratedAtUtc,
    SchedulerStateDto SchedulerState,
    RoomQueueDto Room1,
    RoomQueueDto Room2,
    RoomQueueDto Room3,
    RoomQueueDto Room4,
    int CompletedCount,
    int TotalRegistrations,
    IReadOnlyList<QueueEntryDto> AllVisits);

/// <summary>Response payload for <see cref="ProtocolActions.CallNext"/>.</summary>
public sealed record CallNextResult(
    string RoomName,
    bool HasPatient,
    QueueEntryDto? Patient,
    int RemainingInRoom,
    SchedulerStateDto SchedulerState,
    DateTimeOffset CalledAtUtc,
    string SelectionReason,
    string Note);

/// <summary>Request payload for <see cref="ProtocolActions.GetPatientPosition"/>.</summary>
public sealed record GetPatientPositionPayload(
    string? VisitId = null,
    string? PatientCode = null);

/// <summary>Response payload for <see cref="ProtocolActions.GetPatientPosition"/> (D2 verification).</summary>
public sealed record PatientPositionResult(
    bool Found,
    QueueEntryDto? Patient,
    int PositionInRoomQueue,
    int TotalWaitingInRoom,
    string? RoomName,
    string Explanation);

/// <summary>Request payload for <see cref="ProtocolActions.OrderParaclinical"/> (D2 &amp; D3).</summary>
public sealed record OrderParaclinicalPayload(
    string VisitId,
    string TargetRoom,
    string? Notes = null);

/// <summary>Request payload for <see cref="ProtocolActions.CompleteRoom"/> (P2/P3 completion -> DA_QUAY_LAI_P1).</summary>
public sealed record CompleteRoomPayload(
    string VisitId,
    string RoomName,
    string? ResultSummary = null,
    string? FileId = null);

/// <summary>Request payload for <see cref="ProtocolActions.IssuePrescription"/> (P1 -> CHO_QUAY_THUOC).</summary>
public sealed record IssuePrescriptionPayload(
    string VisitId,
    string Diagnosis,
    string Medications,
    string? Notes = null,
    string? FollowUpOrderRoom = null,
    string? FollowUpDate = null);

/// <summary>Request payload for <see cref="ProtocolActions.DispenseMedicine"/> (P4 -> HOAN_TAT, D7).</summary>
public sealed record DispenseMedicinePayload(
    string VisitId,
    string? PharmacistNote = null);

/// <summary>Request payload for <see cref="ProtocolActions.CreatePendingOrder"/> (D3 setup / follow-up order).</summary>
public sealed record CreatePendingOrderPayload(
    string PatientCode,
    string TargetRoom,
    string? FollowUpDate = null,
    string? SourceVisitId = null,
    string? Notes = null);

/// <summary>Response payload for <see cref="ProtocolActions.CreatePendingOrder"/>.</summary>
public sealed record PendingOrderResult(
    string OrderId,
    string PatientCode,
    string TargetRoom,
    string Status,
    string? FollowUpDate,
    string? SourceVisitId,
    string? Notes,
    DateTimeOffset CreatedAtUtc);

/// <summary>Response payload for state transition commands (OrderParaclinical, CompleteRoom, IssuePrescription, DispenseMedicine).</summary>
public sealed record VisitTransitionResult(
    QueueEntryDto Visit,
    PatientStatus PreviousStatus,
    PatientStatus NewStatus,
    int PositionInNewQueue,
    string Message,
    string? PrescriptionId = null,
    string? PendingOrderId = null);

/// <summary>Response payload for <see cref="ProtocolActions.GetSessionSummary"/> (D7 end-of-session verification).</summary>
public sealed record SessionSummaryResult(
    DateTimeOffset GeneratedAtUtc,
    int TotalRegistrations,
    int SumOfStatusCounts,
    IReadOnlyDictionary<string, int> CountsByStatus,
    int InvalidStateCount,
    IReadOnlyList<string> DeadlockedVisitIds,
    bool IsConsistent);

using EntClinic.Protocol;

namespace EntClinic.Server.Scheduling;

/// <summary>
/// Persisted Room 1 scheduler cursor ensuring deterministic, crash-recoverable execution
/// of Law 1 (2 Appointed : 1 Walk-in) and Law 2 (1 Returned : 1 New).
/// </summary>
public sealed record SchedulerCursor(
    bool PreferReturnedNext = true,
    int ConsecutiveAppointedCalled = 0)
{
    public SchedulerStateDto ToDto() => new(
        PreferReturnedNext: PreferReturnedNext,
        ConsecutiveAppointedCalled: ConsecutiveAppointedCalled,
        AppointedPerWalkInRatio: QueueSchedulerRules.AppointedPerWalkIn,
        ReturnedPerNewRatio: QueueSchedulerRules.ReturnedPerNew,
        MaxWalkInWaitWithoutReturns: QueueSchedulerRules.MaxWalkInWaitWithoutReturns,
        MaxWalkInWaitWithReturns: QueueSchedulerRules.MaxWalkInWaitWithReturns,
        MaxNewWaitWithReturns: QueueSchedulerRules.MaxNewWaitWithReturns,
        MaxFirstReturnWait: QueueSchedulerRules.MaxFirstReturnWait);
}

/// <summary>Server-side scheduling projection entity representing one clinical visit persisted in SQLite.</summary>
public sealed record ScheduledVisit(
    int QueueNumber,
    string VisitId,
    string TicketCode,
    string PatientCode,
    string FullName,
    bool HasAppointment,
    PatientStatus Status,
    long QueueEnteredSeq,
    string? PendingOrderRoom,
    string? ActivePendingOrderId,
    bool HasDoneAudiometry,
    bool HasDoneEndoscopy,
    bool HasPrescription,
    string? FollowUpOrderRoom,
    string? FollowUpDate,
    DateTimeOffset RegisteredAtUtc,
    DateTimeOffset? CalledAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string? RoutingReason)
{
    public QueueEntryDto ToDto(int positionInQueue, string lane) => new(
        VisitId: VisitId,
        QueueNumber: QueueNumber,
        TicketCode: TicketCode,
        PatientCode: PatientCode,
        FullName: FullName,
        HasAppointment: HasAppointment,
        Status: Status,
        StatusDisplay: PatientStatusMetadata.GetDisplayName(Status),
        RoomName: PatientStatusMetadata.GetRoomName(Status),
        PositionInQueue: positionInQueue,
        Lane: lane,
        HasDoneAudiometry: HasDoneAudiometry,
        HasDoneEndoscopy: HasDoneEndoscopy,
        HasPrescription: HasPrescription,
        FollowUpOrderRoom: FollowUpOrderRoom,
        FollowUpDate: FollowUpDate,
        RegisteredAtUtc: RegisteredAtUtc,
        QueueEnteredSeq: QueueEnteredSeq,
        CalledAtUtc: CalledAtUtc,
        RoutingReason: RoutingReason);
}

/// <summary>Projected slot inside an ordered clinic room queue.</summary>
public sealed record ProjectedQueueItem(
    ScheduledVisit Visit,
    int PositionInQueue,
    string Lane,
    string SelectionReason);

/// <summary>Result of selecting the next waiting patient for Room 1.</summary>
public sealed record Room1SelectionResult(
    ScheduledVisit? Selected,
    string Lane,
    SchedulerCursor NextCursor,
    string SelectionReason);

/// <summary>Result of validating a state transition inside <see cref="PatientStateMachine"/>.</summary>
public sealed record StateTransitionDecision(
    bool Allowed,
    PatientStatus? TargetStatus,
    string? ErrorCode,
    string Reason)
{
    public static StateTransitionDecision Allow(PatientStatus targetStatus, string reason) =>
        new(true, targetStatus, null, reason);

    public static StateTransitionDecision Deny(string errorCode, string reason) =>
        new(false, null, errorCode, reason);
}

/// <summary>Outcome wrapper returned by repository/workflow operations to <see cref="EntTcpServer"/>.</summary>
public sealed record WorkflowResult<T>(
    bool Ok,
    T? Data = default,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool IsDuplicate = false)
{
    public static WorkflowResult<T> Success(T data, bool isDuplicate = false) =>
        new(true, data, null, null, isDuplicate);

    public static WorkflowResult<T> Failure(string errorCode, string errorMessage) =>
        new(false, default, errorCode, errorMessage, false);
}

using EntClinic.Protocol;
using EntClinic.Server.Scheduling;

namespace EntClinic.Tests;

public sealed class PatientStateMachineTests
{
    private static ScheduledVisit MakeVisit(
        PatientStatus status,
        bool doneAudiometry = false,
        bool doneEndoscopy = false,
        bool hasPrescription = false) =>
        new(
            QueueNumber: 1,
            VisitId: "V-20261222-0001",
            TicketCode: "H-001",
            PatientCode: "BN-001",
            FullName: "Nguyen Van A",
            HasAppointment: true,
            Status: status,
            QueueEnteredSeq: 1,
            PendingOrderRoom: null,
            ActivePendingOrderId: null,
            HasDoneAudiometry: doneAudiometry,
            HasDoneEndoscopy: doneEndoscopy,
            HasPrescription: hasPrescription,
            FollowUpOrderRoom: null,
            FollowUpDate: null,
            RegisteredAtUtc: DateTimeOffset.UtcNow,
            CalledAtUtc: null,
            CompletedAtUtc: null,
            RoutingReason: null);

    [Theory]
    [InlineData("PHONG_2", PatientStatus.CHO_PHONG_2)]
    [InlineData("P2", PatientStatus.CHO_PHONG_2)]
    [InlineData("AUDIOMETRY", PatientStatus.CHO_PHONG_2)]
    [InlineData("PHONG_3", PatientStatus.CHO_PHONG_3)]
    [InlineData("P3", PatientStatus.CHO_PHONG_3)]
    [InlineData("ENDOSCOPY", PatientStatus.CHO_PHONG_3)]
    [InlineData(null, PatientStatus.CHO_PHONG_1)]
    [InlineData("", PatientStatus.CHO_PHONG_1)]
    public void D3_InitialRouting_RoutesDirectlyToParaclinicalRoomWhenPendingOrderExists(
        string? pendingRoom,
        PatientStatus expected)
    {
        (PatientStatus status, _, string reason) = PatientStateMachine.DetermineInitialRouting(pendingRoom, fromPreviousVisitOrder: true);
        Assert.Equal(expected, status);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void D3_OrderParaclinical_RejectsDuplicateAudiometryOrEndoscopyWithClearReason()
    {
        ScheduledVisit afterAudiometry = MakeVisit(PatientStatus.DANG_KHAM_P1, doneAudiometry: true);

        StateTransitionDecision dupAudio = PatientStateMachine.ValidateOrderParaclinical(afterAudiometry, ClinicRooms.Room2);
        Assert.False(dupAudio.Allowed);
        Assert.Equal(ProtocolErrorCodes.DuplicateOrder, dupAudio.ErrorCode);
        Assert.Contains("đo thính lực", dupAudio.Reason, StringComparison.OrdinalIgnoreCase);

        // Ordering the OTHER paraclinical service (Endoscopy) is still allowed!
        StateTransitionDecision allowEndo = PatientStateMachine.ValidateOrderParaclinical(afterAudiometry, ClinicRooms.Room3);
        Assert.True(allowEndo.Allowed);
        Assert.Equal(PatientStatus.CHO_PHONG_3, allowEndo.TargetStatus);

        ScheduledVisit afterEndoscopy = MakeVisit(PatientStatus.DANG_KHAM_P1, doneEndoscopy: true);
        StateTransitionDecision dupEndo = PatientStateMachine.ValidateOrderParaclinical(afterEndoscopy, ClinicRooms.Room3);
        Assert.False(dupEndo.Allowed);
        Assert.Equal(ProtocolErrorCodes.DuplicateOrder, dupEndo.ErrorCode);
        Assert.Contains("nội soi", dupEndo.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(PatientStatus.CHO_PHONG_1)]
    [InlineData(PatientStatus.CHO_PHONG_2)]
    [InlineData(PatientStatus.CHO_PHONG_3)]
    [InlineData(PatientStatus.DA_QUAY_LAI_P1)]
    [InlineData(PatientStatus.CHO_QUAY_THUOC)]
    [InlineData(PatientStatus.HOAN_TAT)]
    public void OrderParaclinical_WhenNotInRoom1Exam_IsRejected(PatientStatus status)
    {
        ScheduledVisit visit = MakeVisit(status);
        StateTransitionDecision decision = PatientStateMachine.ValidateOrderParaclinical(visit, ClinicRooms.Room2);
        Assert.False(decision.Allowed);
        Assert.Equal(ProtocolErrorCodes.InvalidStateTransition, decision.ErrorCode);
    }

    [Theory]
    [InlineData(PatientStatus.CHO_PHONG_1)]
    [InlineData(PatientStatus.DANG_KHAM_P1)]
    [InlineData(PatientStatus.CHO_PHONG_2)]
    [InlineData(PatientStatus.CHO_PHONG_3)]
    [InlineData(PatientStatus.DA_QUAY_LAI_P1)]
    public void D7_DispenseMedicine_WithoutPrescription_IsRejectedWithNoPrescriptionReason(PatientStatus status)
    {
        ScheduledVisit visit = MakeVisit(status, hasPrescription: false);
        StateTransitionDecision decision = PatientStateMachine.ValidateDispenseMedicine(visit);

        Assert.False(decision.Allowed);
        Assert.Equal(ProtocolErrorCodes.NoPrescription, decision.ErrorCode);
        Assert.Contains("chưa có toa", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void D7_DispenseMedicine_ValidAndAlreadyCompletedCases()
    {
        ScheduledVisit ready = MakeVisit(PatientStatus.CHO_QUAY_THUOC, hasPrescription: true);
        StateTransitionDecision ok = PatientStateMachine.ValidateDispenseMedicine(ready);
        Assert.True(ok.Allowed);
        Assert.Equal(PatientStatus.HOAN_TAT, ok.TargetStatus);

        ScheduledVisit done = MakeVisit(PatientStatus.HOAN_TAT, hasPrescription: true);
        StateTransitionDecision dup = PatientStateMachine.ValidateDispenseMedicine(done);
        Assert.False(dup.Allowed);
        Assert.Equal(ProtocolErrorCodes.AlreadyDispensed, dup.ErrorCode);
    }

    [Fact]
    public void StateMachine_EveryNonTerminalStateCanReachHoanTatAndHasNoDeadlock()
    {
        foreach (PatientStatus status in PatientStateMachine.AllValidStates)
        {
            if (status == PatientStatus.HOAN_TAT)
            {
                Assert.Empty(PatientStateMachine.GetAllowedNextStates(status));
                continue;
            }

            // BFS reachability check to HOAN_TAT
            var visited = new HashSet<PatientStatus> { status };
            var queue = new Queue<PatientStatus>();
            queue.Enqueue(status);

            bool reachesCompleted = false;
            while (queue.Count > 0)
            {
                PatientStatus current = queue.Dequeue();
                foreach (PatientStatus next in PatientStateMachine.GetAllowedNextStates(current))
                {
                    if (next == PatientStatus.HOAN_TAT)
                    {
                        reachesCompleted = true;
                        break;
                    }

                    if (visited.Add(next))
                    {
                        queue.Enqueue(next);
                    }
                }
            }

            Assert.True(reachesCompleted, $"State {status} has no valid transition path to HOAN_TAT.");
        }

        // Corrupted state (CHO_QUAY_THUOC without prescription) is flagged as deadlocked.
        Assert.True(PatientStateMachine.IsDeadlocked(MakeVisit(PatientStatus.CHO_QUAY_THUOC, hasPrescription: false)));
        Assert.False(PatientStateMachine.IsDeadlocked(MakeVisit(PatientStatus.CHO_QUAY_THUOC, hasPrescription: true)));
    }
}

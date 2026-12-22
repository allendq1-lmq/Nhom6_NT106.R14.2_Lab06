using EntClinic.Protocol;
using EntClinic.Server.Scheduling;

namespace EntClinic.Tests;

public sealed class QueueSchedulerRulesTests
{
    private static ScheduledVisit MakeVisit(
        int seq,
        string code,
        bool hasAppointment,
        PatientStatus status = PatientStatus.CHO_PHONG_1) =>
        new(
            QueueNumber: seq,
            VisitId: $"V-TEST-{seq:D4}",
            TicketCode: QueueSchedulerRules.FormatTicketCode(hasAppointment, seq),
            PatientCode: code,
            FullName: $"Patient {code}",
            HasAppointment: hasAppointment,
            Status: status,
            QueueEnteredSeq: seq,
            PendingOrderRoom: null,
            ActivePendingOrderId: null,
            HasDoneAudiometry: status == PatientStatus.DA_QUAY_LAI_P1,
            HasDoneEndoscopy: false,
            HasPrescription: false,
            FollowUpOrderRoom: null,
            FollowUpDate: null,
            RegisteredAtUtc: DateTimeOffset.UtcNow,
            CalledAtUtc: null,
            CompletedAtUtc: null,
            RoutingReason: null);

    [Fact]
    public void D1_Round1_Interleaved3AppointedAnd3WalkIn_MatchesExactHandCalculatedOrder()
    {
        // Interleaved registration: H1, V1, H2, V2, H3, V3
        var waiting = new List<ScheduledVisit>
        {
            MakeVisit(1, "H1", hasAppointment: true),
            MakeVisit(2, "V1", hasAppointment: false),
            MakeVisit(3, "H2", hasAppointment: true),
            MakeVisit(4, "V2", hasAppointment: false),
            MakeVisit(5, "H3", hasAppointment: true),
            MakeVisit(6, "V3", hasAppointment: false)
        };

        var cursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: 0);
        IReadOnlyList<ProjectedQueueItem> projected = QueueSchedulerRules.ProjectRoom1Queue(waiting, cursor);

        string[] expectedOrder = ["H1", "H2", "V1", "H3", "V2", "V3"];
        Assert.Equal(expectedOrder, projected.Select(p => p.Visit.PatientCode).ToArray());
        Assert.Equal([1, 2, 3, 4, 5, 6], projected.Select(p => p.PositionInQueue).ToArray());

        // Step-by-step SelectNextForRoom1 must match the projection identically.
        var remaining = new List<ScheduledVisit>(waiting);
        var called = new List<string>();
        while (remaining.Count > 0)
        {
            Room1SelectionResult res = QueueSchedulerRules.SelectNextForRoom1(remaining, cursor);
            Assert.NotNull(res.Selected);
            called.Add(res.Selected.PatientCode);
            remaining.Remove(res.Selected);
            cursor = res.NextCursor;
        }

        Assert.Equal(expectedOrder, called.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void D1_Round2_TenAppointedAndTwoWalkIn_WalkInsGuaranteedWithinStrictBounds(int initialConsecutive)
    {
        var waiting = new List<ScheduledVisit>();
        int seq = 1;
        for (int i = 1; i <= 10; i++)
        {
            waiting.Add(MakeVisit(seq++, $"H{i}", hasAppointment: true));
        }

        waiting.Add(MakeVisit(seq++, "V1", hasAppointment: false));
        waiting.Add(MakeVisit(seq++, "V2", hasAppointment: false));

        var cursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: initialConsecutive);
        IReadOnlyList<ProjectedQueueItem> projected = QueueSchedulerRules.ProjectRoom1Queue(waiting, cursor);

        int v1Pos = projected.Single(p => p.Visit.PatientCode == "V1").PositionInQueue;
        int v2Pos = projected.Single(p => p.Visit.PatientCode == "V2").PositionInQueue;

        Assert.InRange(v1Pos, 1, 3);
        Assert.InRange(v2Pos, 2, 6);

        if (initialConsecutive == 0)
        {
            Assert.Equal(3, v1Pos);
            Assert.Equal(6, v2Pos);
        }
    }

    [Fact]
    public void D1_StreamingFloodOf100Appointed_NeverStarvesWaitingWalkIns()
    {
        var waiting = new List<ScheduledVisit>
        {
            MakeVisit(1, "V1", hasAppointment: false),
            MakeVisit(2, "V2", hasAppointment: false),
            MakeVisit(3, "V3", hasAppointment: false)
        };

        var cursor = new SchedulerCursor();
        int nextSeq = 4;
        var turnCalled = new Dictionary<string, int>();

        for (int turn = 1; turn <= 12; turn++)
        {
            // Continuously inject new Appointed patients before every call.
            waiting.Add(MakeVisit(nextSeq++, $"H{turn}", hasAppointment: true));
            waiting.Add(MakeVisit(nextSeq++, $"H{turn}b", hasAppointment: true));

            Room1SelectionResult res = QueueSchedulerRules.SelectNextForRoom1(waiting, cursor);
            Assert.NotNull(res.Selected);
            turnCalled[res.Selected.PatientCode] = turn;
            waiting.Remove(res.Selected);
            cursor = res.NextCursor;
        }

        Assert.True(turnCalled["V1"] <= 3, $"V1 called at turn {turnCalled["V1"]}, expected <= 3.");
        Assert.True(turnCalled["V2"] <= 6, $"V2 called at turn {turnCalled["V2"]}, expected <= 6.");
        Assert.True(turnCalled["V3"] <= 9, $"V3 called at turn {turnCalled["V3"]}, expected <= 9.");
    }

    [Fact]
    public void D2_Round1_ReturningPatientA_With10NewWaiting_PlacedAtPosition1Or2NotEnd()
    {
        // A returned from Room 2 while 10 newly registered patients wait.
        var waiting = new List<ScheduledVisit>();
        for (int i = 1; i <= 10; i++)
        {
            waiting.Add(MakeVisit(i, $"N{i}", hasAppointment: i % 2 == 1, PatientStatus.CHO_PHONG_1));
        }

        waiting.Add(MakeVisit(11, "A", hasAppointment: true, PatientStatus.DA_QUAY_LAI_P1));

        // Case 1: Previous Room 1 call was a New patient (PreferReturnedNext = true) -> Position #1.
        IReadOnlyList<ProjectedQueueItem> afterNewCall = QueueSchedulerRules.ProjectRoom1Queue(
            waiting, new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: 1));
        Assert.Equal(1, afterNewCall.Single(p => p.Visit.PatientCode == "A").PositionInQueue);
        Assert.Equal(QueueLanes.Returned, afterNewCall[0].Lane);

        // Case 2: Previous Room 1 call was another Returning patient (PreferReturnedNext = false) -> Position #2.
        IReadOnlyList<ProjectedQueueItem> afterReturnCall = QueueSchedulerRules.ProjectRoom1Queue(
            waiting, new SchedulerCursor(PreferReturnedNext: false, ConsecutiveAppointedCalled: 1));
        Assert.Equal(2, afterReturnCall.Single(p => p.Visit.PatientCode == "A").PositionInQueue);
    }

    [Fact]
    public void D2_Round2_ContinuousReturningStream_GuaranteesTwoWaitingNewPatientsCalledWithin4Turns()
    {
        // 2 new patients waiting while a returning patient arrives before EVERY single call.
        var waiting = new List<ScheduledVisit>
        {
            MakeVisit(1, "M1", hasAppointment: true, PatientStatus.CHO_PHONG_1),
            MakeVisit(2, "M2", hasAppointment: false, PatientStatus.CHO_PHONG_1)
        };

        var cursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: 0);
        var turnCalled = new Dictionary<string, int>();
        int nextSeq = 3;

        for (int turn = 1; turn <= 10; turn++)
        {
            waiting.Add(MakeVisit(nextSeq++, $"R{turn}", hasAppointment: true, PatientStatus.DA_QUAY_LAI_P1));

            Room1SelectionResult res = QueueSchedulerRules.SelectNextForRoom1(waiting, cursor);
            Assert.NotNull(res.Selected);
            turnCalled[res.Selected.PatientCode] = turn;
            waiting.Remove(res.Selected);
            cursor = res.NextCursor;
        }

        Assert.True(turnCalled["M1"] <= 2, $"M1 called at turn {turnCalled["M1"]}, expected <= 2.");
        Assert.True(turnCalled["M2"] <= 4, $"M2 called at turn {turnCalled["M2"]}, expected <= 4.");
    }

    [Fact]
    public void Combined_WorstCaseFlood_InfiniteReturnsAndAppointed_FollowsStrict6TurnCycle()
    {
        var waiting = new List<ScheduledVisit>();
        int seq = 1;
        for (int i = 1; i <= 6; i++)
        {
            waiting.Add(MakeVisit(seq++, $"R{i}", hasAppointment: true, PatientStatus.DA_QUAY_LAI_P1));
            waiting.Add(MakeVisit(seq++, $"H{i}", hasAppointment: true, PatientStatus.CHO_PHONG_1));
            waiting.Add(MakeVisit(seq++, $"V{i}", hasAppointment: false, PatientStatus.CHO_PHONG_1));
        }

        var cursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: 0);
        IReadOnlyList<ProjectedQueueItem> projected = QueueSchedulerRules.ProjectRoom1Queue(waiting, cursor);

        string[] first12 = projected.Take(12).Select(p => p.Visit.PatientCode).ToArray();
        Assert.Equal(
            ["R1", "H1", "R2", "H2", "R3", "V1", "R4", "H3", "R5", "H4", "R6", "V2"],
            first12);
    }

    [Fact]
    public void ProjectionInvariant_HeadOfProjectionAlwaysMatchesSelectNext()
    {
        var waiting = new List<ScheduledVisit>();
        var cursor = new SchedulerCursor();
        int seq = 1;

        for (int i = 0; i < 30; i++)
        {
            PatientStatus status = (i % 4 == 0) ? PatientStatus.DA_QUAY_LAI_P1 : PatientStatus.CHO_PHONG_1;
            waiting.Add(MakeVisit(seq++, $"P{i}", hasAppointment: i % 3 != 0, status));
        }

        while (waiting.Count > 0)
        {
            IReadOnlyList<ProjectedQueueItem> projection = QueueSchedulerRules.ProjectRoom1Queue(waiting, cursor);
            Room1SelectionResult next = QueueSchedulerRules.SelectNextForRoom1(waiting, cursor);

            Assert.NotNull(next.Selected);
            Assert.Equal(projection[0].Visit.VisitId, next.Selected.VisitId);
            Assert.Equal(projection[0].Lane, next.Lane);

            waiting.Remove(next.Selected);
            cursor = next.NextCursor;
        }
    }
}

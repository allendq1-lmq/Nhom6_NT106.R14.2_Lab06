using EntClinic.Protocol;

namespace EntClinic.Server.Scheduling;

/// <summary>
/// Pure, deterministic F2 Queue Scheduling Engine for ENT Clinic Room 1 (D1 &amp; D2)
/// and FIFO queues for Rooms 2, 3, and 4.
/// <para>
/// <b>Law 1 (D1 — Appointed vs Walk-in inside New group N):</b>
/// Weighted Round-Robin <b>2 Appointed (H) : 1 Walk-in (V)</b>.
/// When no returning patients are waiting, the head Walk-in waits at most <b>2</b> turns
/// (called by turn &lt;= 3), and the k-th Walk-in is called by turn &lt;= 3k regardless of how many
/// Appointed patients arrive continuously.
/// </para>
/// <para>
/// <b>Law 2 (D2 — Returning R vs New N at Room 1):</b>
/// Strict Alternating <b>1 Returned (R) : 1 New (N)</b>.
/// Returning patients are never pushed behind newly registered patients (first returner waits at most <b>1</b> turn,
/// position #1 or #2), while waiting New patients are guaranteed at least 1 slot every 2 calls
/// (first waiting New patient waits at most <b>1</b> turn, called by turn &lt;= 2; two waiting New patients
/// are called by turns &lt;= 2 and &lt;= 4 even under an infinite returning stream).
/// </para>
/// <para>
/// <b>Combined Saturated Cycle (R, H, V all non-empty):</b>
/// <c>R -&gt; H -&gt; R -&gt; H -&gt; R -&gt; V</c> (3R : 2H : 1V over 6 turns).
/// Even under simultaneous infinite floods of both Returning and Appointed patients,
/// the head Walk-in waits at most <b>5</b> turns (called by turn &lt;= 6).
/// </para>
/// </summary>
public static class QueueSchedulerRules
{
    /// <summary>Law 1 parameter: maximum consecutive Appointed (H) calls before serving a waiting Walk-in (V).</summary>
    public const int AppointedPerWalkIn = 2;

    /// <summary>Law 2 parameter: maximum consecutive Returning (R) calls before serving a waiting New (N) patient.</summary>
    public const int ReturnedPerNew = 1;

    /// <summary>Upper bound on turns the front Walk-in waits when R is empty (called at turn &lt;= 3).</summary>
    public const int MaxWalkInWaitWithoutReturns = AppointedPerWalkIn;

    /// <summary>Upper bound on turns the front Walk-in waits even under infinite R + H streams (called at turn &lt;= 6).</summary>
    public const int MaxWalkInWaitWithReturns = (AppointedPerWalkIn + 1) * (ReturnedPerNew + 1) - 1;

    /// <summary>Upper bound on turns the front New patient waits even under an infinite R stream (called at turn &lt;= 2).</summary>
    public const int MaxNewWaitWithReturns = ReturnedPerNew;

    /// <summary>Upper bound on turns the front Returning patient waits regardless of how many New patients wait (pos #1 or #2).</summary>
    public const int MaxFirstReturnWait = 1;

    /// <summary>Formats a typed clinic ticket code (H-001 for Appointed, V-001 for Walk-in).</summary>
    public static string FormatTicketCode(bool hasAppointment, int laneSequence) =>
        hasAppointment ? $"H-{laneSequence:D3}" : $"V-{laneSequence:D3}";

    /// <summary>
    /// Deterministically selects the next patient to call into Room 1 and computes the next persisted cursor.
    /// </summary>
    public static Room1SelectionResult SelectNextForRoom1(
        IReadOnlyList<ScheduledVisit> waitingRoom1,
        SchedulerCursor cursor)
    {
        ArgumentNullException.ThrowIfNull(waitingRoom1);
        ArgumentNullException.ThrowIfNull(cursor);

        var returned = new List<ScheduledVisit>();
        var appointed = new List<ScheduledVisit>();
        var walkIn = new List<ScheduledVisit>();

        foreach (ScheduledVisit visit in waitingRoom1)
        {
            if (visit.Status == PatientStatus.DA_QUAY_LAI_P1)
            {
                returned.Add(visit);
            }
            else if (visit.Status == PatientStatus.CHO_PHONG_1)
            {
                if (visit.HasAppointment)
                {
                    appointed.Add(visit);
                }
                else
                {
                    walkIn.Add(visit);
                }
            }
        }

        returned.Sort(CompareFifo);
        appointed.Sort(CompareFifo);
        walkIn.Sort(CompareFifo);

        return SelectFromPartitionedLanes(returned, appointed, walkIn, cursor);
    }

    /// <summary>
    /// Projects the exact ordered waiting list for Room 1 (1-based positions <c>1..N</c>)
    /// without mutating external state.
    /// Invariant: <c>ProjectRoom1Queue(waiting, cursor)[0].Visit</c> is ALWAYS identical to
    /// <c>SelectNextForRoom1(waiting, cursor).Selected</c>.
    /// </summary>
    public static IReadOnlyList<ProjectedQueueItem> ProjectRoom1Queue(
        IReadOnlyList<ScheduledVisit> waitingRoom1,
        SchedulerCursor cursor)
    {
        ArgumentNullException.ThrowIfNull(waitingRoom1);
        ArgumentNullException.ThrowIfNull(cursor);

        var returned = new List<ScheduledVisit>();
        var appointed = new List<ScheduledVisit>();
        var walkIn = new List<ScheduledVisit>();

        foreach (ScheduledVisit visit in waitingRoom1)
        {
            if (visit.Status == PatientStatus.DA_QUAY_LAI_P1)
            {
                returned.Add(visit);
            }
            else if (visit.Status == PatientStatus.CHO_PHONG_1)
            {
                if (visit.HasAppointment)
                {
                    appointed.Add(visit);
                }
                else
                {
                    walkIn.Add(visit);
                }
            }
        }

        returned.Sort(CompareFifo);
        appointed.Sort(CompareFifo);
        walkIn.Sort(CompareFifo);

        int total = returned.Count + appointed.Count + walkIn.Count;
        var projected = new List<ProjectedQueueItem>(total);
        SchedulerCursor simCursor = cursor;

        int rIdx = 0;
        int hIdx = 0;
        int vIdx = 0;

        for (int pos = 1; pos <= total; pos++)
        {
            bool hasR = rIdx < returned.Count;
            bool hasH = hIdx < appointed.Count;
            bool hasV = vIdx < walkIn.Count;
            bool hasN = hasH || hasV;

            ScheduledVisit chosen;
            string lane;
            string reason;

            if (hasR && (!hasN || simCursor.PreferReturnedNext))
            {
                chosen = returned[rIdx++];
                lane = QueueLanes.Returned;
                simCursor = simCursor with { PreferReturnedNext = false };
                reason = hasN
                    ? "Luật 2 (1 Quay lại : 1 Mới): ưu tiên lượt bệnh nhân quay lại Phòng 1."
                    : "Làn Quay lại (R): không có bệnh nhân mới đang chờ.";
            }
            else if (hasH && hasV)
            {
                if (simCursor.ConsecutiveAppointedCalled < AppointedPerWalkIn)
                {
                    chosen = appointed[hIdx++];
                    lane = QueueLanes.Appointed;
                    int nextCount = simCursor.ConsecutiveAppointedCalled + 1;
                    simCursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: nextCount);
                    reason = $"Luật 1 (2 Có hẹn : 1 Vãng lai): lượt Có hẹn {nextCount}/{AppointedPerWalkIn}.";
                }
                else
                {
                    chosen = walkIn[vIdx++];
                    lane = QueueLanes.WalkIn;
                    simCursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: 0);
                    reason = "Luật 1 (2 Có hẹn : 1 Vãng lai): đã đủ 2 lượt Có hẹn — gọi Vãng lai chống đẩy lùi vô hạn.";
                }
            }
            else if (hasH)
            {
                chosen = appointed[hIdx++];
                lane = QueueLanes.Appointed;
                int nextCount = Math.Min(simCursor.ConsecutiveAppointedCalled + 1, AppointedPerWalkIn);
                simCursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: nextCount);
                reason = "Làn Có hẹn (H): không có bệnh nhân Vãng lai đang chờ.";
            }
            else
            {
                chosen = walkIn[vIdx++];
                lane = QueueLanes.WalkIn;
                simCursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: 0);
                reason = "Làn Vãng lai (V): không có bệnh nhân Có hẹn đang chờ.";
            }

            projected.Add(new ProjectedQueueItem(chosen, pos, lane, reason));
        }

        return projected;
    }

    /// <summary>Projects a strict FIFO queue (Rooms 2, 3, and 4) ordered by entry sequence.</summary>
    public static IReadOnlyList<ProjectedQueueItem> ProjectFifoQueue(
        IReadOnlyList<ScheduledVisit> visitsInRoom,
        string roomName)
    {
        ArgumentNullException.ThrowIfNull(visitsInRoom);

        var ordered = new List<ScheduledVisit>(visitsInRoom);
        ordered.Sort(CompareFifo);

        var result = new List<ProjectedQueueItem>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            result.Add(new ProjectedQueueItem(
                Visit: ordered[i],
                PositionInQueue: i + 1,
                Lane: QueueLanes.Fifo,
                SelectionReason: $"Hàng đợi FIFO tại {ClinicRooms.GetDisplayName(roomName)} (vị trí #{i + 1})."));
        }

        return result;
    }

    /// <summary>Selects the next FIFO patient for Room 2, 3, or 4 (preferring the earliest uncalled patient).</summary>
    public static ScheduledVisit? SelectNextFifo(IReadOnlyList<ScheduledVisit> visitsInRoom)
    {
        ArgumentNullException.ThrowIfNull(visitsInRoom);
        if (visitsInRoom.Count == 0)
        {
            return null;
        }

        var ordered = new List<ScheduledVisit>(visitsInRoom);
        ordered.Sort(CompareFifo);

        foreach (ScheduledVisit visit in ordered)
        {
            if (visit.CalledAtUtc is null)
            {
                return visit;
            }
        }

        return ordered[0];
    }

    private static Room1SelectionResult SelectFromPartitionedLanes(
        List<ScheduledVisit> returned,
        List<ScheduledVisit> appointed,
        List<ScheduledVisit> walkIn,
        SchedulerCursor cursor)
    {
        bool hasR = returned.Count > 0;
        bool hasH = appointed.Count > 0;
        bool hasV = walkIn.Count > 0;
        bool hasN = hasH || hasV;

        if (!hasR && !hasN)
        {
            return new Room1SelectionResult(
                Selected: null,
                Lane: QueueLanes.Active,
                NextCursor: cursor,
                SelectionReason: "Không có bệnh nhân đang chờ tại Phòng 1.");
        }

        // Law 2 (D2): 1 Returned (R) : 1 New (N)
        if (hasR && (!hasN || cursor.PreferReturnedNext))
        {
            ScheduledVisit selected = returned[0];
            SchedulerCursor nextCursor = cursor with { PreferReturnedNext = false };
            string reason = hasN
                ? "Luật 2 (1 Quay lại : 1 Mới): ưu tiên lượt bệnh nhân quay lại Phòng 1."
                : "Làn Quay lại (R): không có bệnh nhân mới đang chờ.";
            return new Room1SelectionResult(selected, QueueLanes.Returned, nextCursor, reason);
        }

        // Law 1 (D1): 2 Appointed (H) : 1 Walk-in (V) within New group (N)
        if (hasH && hasV)
        {
            if (cursor.ConsecutiveAppointedCalled < AppointedPerWalkIn)
            {
                ScheduledVisit selected = appointed[0];
                int nextCount = cursor.ConsecutiveAppointedCalled + 1;
                var nextCursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: nextCount);
                return new Room1SelectionResult(
                    selected,
                    QueueLanes.Appointed,
                    nextCursor,
                    $"Luật 1 (2 Có hẹn : 1 Vãng lai): gọi bệnh nhân Có hẹn thứ {nextCount}/{AppointedPerWalkIn} trong chu kỳ.");
            }
            else
            {
                ScheduledVisit selected = walkIn[0];
                var nextCursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: 0);
                return new Room1SelectionResult(
                    selected,
                    QueueLanes.WalkIn,
                    nextCursor,
                    "Luật 1 (2 Có hẹn : 1 Vãng lai): đã đủ 2 lượt Có hẹn — gọi bệnh nhân Vãng lai chống đẩy lùi vô hạn.");
            }
        }

        if (hasH)
        {
            ScheduledVisit selected = appointed[0];
            int nextCount = Math.Min(cursor.ConsecutiveAppointedCalled + 1, AppointedPerWalkIn);
            var nextCursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: nextCount);
            return new Room1SelectionResult(
                selected,
                QueueLanes.Appointed,
                nextCursor,
                "Làn Có hẹn (H): không có bệnh nhân Vãng lai đang chờ.");
        }

        {
            ScheduledVisit selected = walkIn[0];
            var nextCursor = new SchedulerCursor(PreferReturnedNext: true, ConsecutiveAppointedCalled: 0);
            return new Room1SelectionResult(
                selected,
                QueueLanes.WalkIn,
                nextCursor,
                "Làn Vãng lai (V): không có bệnh nhân Có hẹn đang chờ.");
        }
    }

    public static int CompareFifo(ScheduledVisit a, ScheduledVisit b)
    {
        int seqCmp = a.QueueEnteredSeq.CompareTo(b.QueueEnteredSeq);
        return seqCmp != 0 ? seqCmp : a.QueueNumber.CompareTo(b.QueueNumber);
    }
}

using EntClinic.Protocol;

namespace EntClinic.Server.Database;

/// <summary>
/// Restores durable queue state from SQLite on server startup and verifies integrity (D4, D5).
/// </summary>
public sealed class QueueRecoveryService(IClinicRepository repository)
{
    private readonly IClinicRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));

    /// <summary>
    /// Reloads every persisted queue entry in deterministic <c>(room_name, priority, sort_order, sequence)</c> order
    /// and checks for duplicate queue numbers.
    /// </summary>
    public async Task<QueueRecoveryReport> RecoverAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<QueueEntryRecord> allEntries = await _repository
            .GetQueueSnapshotAsync(roomName: null, includeCompleted: true, cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<DuplicateQueueEntry> duplicates = await _repository
            .CheckDuplicateQueueNumbersAsync(cancellationToken)
            .ConfigureAwait(false);

        var active = allEntries.Where(e => e.Status != PatientStatus.HOAN_TAT).ToList();
        int completedCount = allEntries.Count - active.Count;

        var breakdown = active
            .GroupBy(e => e.Status.ToString())
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new StatusCountEntry(g.Key, g.Count()))
            .ToList();

        return new QueueRecoveryReport(
            TotalActiveEntries: active.Count,
            TotalCompletedEntries: completedCount,
            DuplicateQueueNumberCount: duplicates.Count,
            ActiveStatusBreakdown: breakdown,
            RecoveredActiveQueue: active,
            RecoveredAtUtc: DateTimeOffset.UtcNow);
    }

    /// <summary>Formats a concise multi-line startup summary suitable for live D4 demo console output.</summary>
    public static string FormatConsoleSummary(QueueRecoveryReport report)
    {
        if (report.TotalActiveEntries == 0 && report.TotalCompletedEntries == 0)
        {
            return "[Recovery] Clean database (0 queue entries).";
        }

        string statusText = report.ActiveStatusBreakdown.Count == 0
            ? "none"
            : string.Join(", ", report.ActiveStatusBreakdown.Select(s => $"{s.Status}={s.Count}"));

        return $"[Recovery] Active={report.TotalActiveEntries}, Completed={report.TotalCompletedEntries}, " +
               $"DuplicateQueueNumbers={report.DuplicateQueueNumberCount} | ActiveByStatus: {statusText}";
    }
}

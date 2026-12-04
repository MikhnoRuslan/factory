using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Pipeline;

namespace Factory.Data;

/// <summary>
/// How the reviewer did over a set of tasks (T-038): the tasks the critic reviewed, those that stopped (or went back to
/// Planning) because the critic rejected every round or the judge could not choose, the high remarks humans decided
/// on in such STOPs and how many of them they overruled, and critic rounds per task, overall and until the first accept.
/// </summary>
public sealed record ReviewStats(
    int Tasks, int RoundStops, int Replanned, int HighDecided, int HighOverruled, double? RoundsPerTask, double? RoundsToAccept);

public static class ReviewMetrics
{
    private static readonly HashSet<string> RoundStopCodes = new(StringComparer.Ordinal) { "critic_rejected", "judge_undecided" };

    /// <param name="events">The tasks' journal: at least their <c>stopped</c>, <c>replanned</c> and <c>resolve_stop</c> events.</param>
    /// <param name="critics">The tasks' succeeded critic runs.</param>
    public static ReviewStats Compute(IReadOnlyList<TaskEvent> events, IReadOnlyList<StepRun> critics)
    {
        var rounds = critics.Where(r => r.Step == StepRef.Critic && r.Status == StepRunStatus.Succeeded && r.Fix is null)
            .GroupBy(r => r.TaskId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Id).ToList());
        var stopped = events.Where(e => e.Kind is "stopped" or "replanned" && RoundStopCodes.Contains(Code(e) ?? ""))
            .Select(e => e.TaskId).ToHashSet();
        var replanned = events.Where(e => e.Kind == "replanned").Select(e => e.TaskId).ToHashSet();

        int decided = 0, overruled = 0;
        foreach (var e in events.Where(e => e.Kind == "resolve_stop"))
        {
            if (RoundDecisions.Of(e, events, critics) is { } decision)
            {
                var count = RoundDecisions.HighRemarks(decision.Review).Count;
                decided += count;
                overruled += decision.Overruled ? count : 0;
            }
        }

        var toAccept = rounds.Values.Select(r => r.FindIndex(c => c.Verdict == "accept")).Where(i => i >= 0).Select(i => i + 1.0).ToList();
        return new ReviewStats(
            rounds.Count,
            stopped.Count,
            replanned.Count,
            decided,
            overruled,
            rounds.Count == 0 ? null : rounds.Values.Average(r => r.Count),
            toAccept.Count == 0 ? null : toAccept.Average());
    }

    private static string? Code(TaskEvent e) =>
        e.DetailJson is not null && JsonNode.Parse(e.DetailJson) is JsonObject detail
            ? RoundDecisions.Str(detail, "code")
            : null;
}

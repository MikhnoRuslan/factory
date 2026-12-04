using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Pipeline;

namespace Factory.Data;

/// <summary>
/// A human's STOP decision about the reviewer's rounds (T-038): the review it overruled or upheld. Taking round N
/// overrules the high remarks against round N; rejecting every round with a restart upholds those on the last round.
/// </summary>
/// <param name="Review">The critic's verdict on the round the decision was about.</param>
/// <param name="Overruled">True when the human took the round over the reviewer.</param>
/// <param name="Reason">Why, in the human's words: the reason given for a taken round, the hint of a restart.</param>
public sealed record RoundDecision(StepRun Review, int Round, bool Overruled, string? Reason);

/// <summary>Reads the human's decisions over rounds from the task journal, for project memory and the review metrics.</summary>
public static class RoundDecisions
{
    /// <summary>
    /// The decision a <c>resolve_stop</c> event records about the rounds, or null: another kind of event, a restart
    /// after a STOP that was not about rounds (fixes, a refused task), or a round without the critic's verdict.
    /// </summary>
    public static RoundDecision? Of(TaskEvent e, IReadOnlyList<TaskEvent> events, IReadOnlyList<StepRun> runs)
    {
        if (e.Kind != "resolve_stop" || e.DetailJson is null || JsonNode.Parse(e.DetailJson) is not JsonObject detail)
        {
            return null;
        }

        var reviews = AttemptOf(e, events, runs).Where(r => r.Step == StepRef.Critic && r.Fix is null && r.Round is not null).ToList();
        switch (Str(detail, "action"))
        {
            case "take_round" when detail["round"] is JsonValue value && value.TryGetValue<int>(out var round):
                return reviews.LastOrDefault(r => r.Round == round) is { } taken ? new(taken, round, true, Str(detail, "reason")) : null;

            case "restart" when StopOf(e, detail, events) is "critic_rejected" or "judge_undecided":
                var last = reviews.OrderBy(r => r.Round).ThenBy(r => r.Id).LastOrDefault();
                return last is null ? null : new(last, last.Round!.Value, false, Str(detail, "hint"));

            default:
                return null;
        }
    }

    /// <summary>
    /// The STOP the decision resolved: named by the event, or (for events from before T-038) the code of the task's
    /// last <c>stopped</c> event before it.
    /// </summary>
    private static string? StopOf(TaskEvent decision, JsonObject detail, IReadOnlyList<TaskEvent> events) =>
        Str(detail, "stop")
        ?? (events.LastOrDefault(x => x.TaskId == decision.TaskId && x.Id < decision.Id && x.Kind == "stopped" && x.DetailJson is not null)
            is { } stopped && JsonNode.Parse(stopped.DetailJson!) is JsonObject stop
                ? Str(stop, "code")
                : null);

    /// <summary>
    /// The remarks that made a rejection count (T-037): high, and not about a problem older than the change; one per
    /// text and file.
    /// </summary>
    public static IReadOnlyList<JsonObject> HighRemarks(StepRun review)
    {
        var remarks = review.ResultJson is null ? null : JsonNode.Parse(review.ResultJson)?["remarks"] as JsonArray;
        return [.. (remarks ?? []).OfType<JsonObject>()
            .Where(r => Str(r, "severity") == "high" && Str(r, "text") is not null
                && !(r["pre_existing"] is JsonValue old && old.TryGetValue<bool>(out var isOld) && isOld))
            .DistinctBy(r => (Str(r, "text"), Str(r, "file")))];
    }

    /// <summary>
    /// The succeeded runs of the attempt a STOP decision closed: after the restart or return to Planning before it,
    /// and no later than the decision.
    /// </summary>
    private static IEnumerable<StepRun> AttemptOf(TaskEvent decision, IReadOnlyList<TaskEvent> events, IReadOnlyList<StepRun> runs)
    {
        var start = TaskAttempts.Start(events.Where(x => x.TaskId == decision.TaskId && x.Id < decision.Id));
        return runs.Where(r => r.TaskId == decision.TaskId && r.Id > start && r.CreatedAt <= decision.At
                && r.Status == StepRunStatus.Succeeded && r.ResultJson is not null)
            .OrderBy(r => r.Id);
    }

    internal static string? Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
}

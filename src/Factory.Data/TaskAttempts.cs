using System.Text.Json.Nodes;
using Factory.Domain;

namespace Factory.Data;

/// <summary>
/// Where the task's current attempt begins. A human's restart after a STOP (<c>resolve_stop</c>) and a return to
/// Planning instead of a STOP (<c>replanned</c>, T-038) both start the work again from the base commit; their event
/// names the newest step run before the new attempt, and only the runs after it count for rounds, reviews and reports.
/// </summary>
public static class TaskAttempts
{
    /// <summary>The events that can begin a new attempt.</summary>
    public static bool BeginsAttempt(TaskEvent e) => e.Kind is "resolve_stop" or "replanned" && e.DetailJson is not null;

    /// <summary>The step run after which the event's attempt begins, or null when the event begins none.</summary>
    public static long? After(TaskEvent e) =>
        BeginsAttempt(e) && JsonNode.Parse(e.DetailJson!)?["after_step_run"] is JsonValue value && value.TryGetValue<long>(out var id)
            ? id
            : null;

    /// <summary>The step run after which the latest attempt begins (0 when the task never started again).</summary>
    public static long Start(IEnumerable<TaskEvent> events) => events.Select(After).OfType<long>().DefaultIfEmpty(0).Max();
}

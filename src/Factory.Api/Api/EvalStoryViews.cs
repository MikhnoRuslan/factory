using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Verification.Evals;

namespace Factory.Api.Api;

/// <summary>What the measurement of a case saw (see <see cref="BranchDetails"/>).</summary>
public sealed record EvalCaseDetailsDto(
    IReadOnlyList<string> ScopeViolations, string? OldTestsOutput, string? HiddenTestsOutput, IReadOnlyList<EvalMissedMutantDto> MutantsMissed);

public sealed record EvalMissedMutantDto(string Name, int ExitCode);

/// <summary>A question a step asked and what the human (in an eval, the simulator) answered.</summary>
public sealed record EvalStoryQuestionDto(string Text, string? Answer);

/// <summary>
/// One entry of a case's story: a step run with what it said, or a journal event between steps (<c>Kind</c> <c>event</c>,
/// <c>Name</c> the event: <c>approve_plan</c>, <c>request_plan_changes</c>, <c>resolve_stop</c>, <c>stopped</c> with its
/// code as the verdict and its message as the summary, <c>cancelled</c>).
/// </summary>
public sealed record EvalStoryEntryDto(
    string Id,
    string Kind,
    string Name,
    string Executor,
    string? Model,
    string State,
    int? Round,
    int? Fix,
    int Attempt,
    long? StartedAt,
    long? FinishedAt,
    long Tokens,
    string? Verdict,
    string? Summary,
    IReadOnlyList<string> Points,
    IReadOnlyList<RemarkDto> Remarks,
    IReadOnlyList<EvalStoryQuestionDto> Questions,
    string? Error);

/// <summary>Why a case of an eval run ended the way it did: the task's steps in order and what the measurement saw.</summary>
public sealed record EvalCaseStoryDto(
    string RunId,
    string CaseId,
    string Status,
    string Expected,
    string? Actual,
    string? Error,
    string? TaskId,
    string? TaskStatus,
    string? StopCode,
    string? StopReason,
    EvalCaseDetailsDto? Details,
    IReadOnlyList<EvalStoryEntryDto> Steps);

/// <summary>
/// The story of an eval case for a person to read on the Evals screen (T-027): each step with its verdict and what it
/// said (summary, critic remarks, security findings, failed gates, questions with the simulator's answers), the human
/// actions between them, and the measurement's details.
/// </summary>
public static class EvalStoryViews
{
    private static readonly HashSet<string> Events = new(StringComparer.Ordinal) { "approve_plan", "request_plan_changes", "resolve_stop", "stopped", "cancelled" };

    public static async Task<EvalCaseStoryDto> StoryAsync(
        string id, string caseId, EvalRepository evals, TaskRepository tasks, HumanActionRepository steps, AcceptanceReportRepository reports,
        ApiReadRepository reads, CancellationToken cancellationToken)
    {
        var row = await evals.GetCaseAsync(TaskViews.ParseId(id, "eval_unknown"), caseId, cancellationToken)
            ?? throw ApiException.NotFound("eval_case_unknown", caseId);
        var task = row.TaskId is { } taskId ? await tasks.GetAsync(taskId, cancellationToken) : null;
        var events = task is null ? [] : await tasks.ListEventsAsync(task.Id, cancellationToken);
        var entries = task is null
            ? []
            : await EntriesAsync(task.Id, events, steps, reports, reads, cancellationToken);

        // A STOP the simulator cancelled leaves the task without its code and reason; the journal still has them.
        var lastStop = events.LastOrDefault(e => e.Kind == "stopped" && e.DetailJson is not null) is { } stopped
            ? JsonNode.Parse(stopped.DetailJson!) as JsonObject
            : null;
        var details = BranchDetails.FromJson(row.DetailsJson);
        return new EvalCaseStoryDto(
            id,
            row.CaseId,
            DbValues.EvalCaseStatus.ToDb(row.Status),
            DbValues.EvalOutcome.ToDb(row.Expected),
            row.Actual is { } actual ? DbValues.EvalActual.ToDb(actual) : null,
            row.Error,
            task is null ? null : TaskViews.Id(task.Id),
            task is null ? null : DbValues.TaskStatus.ToDb(task.Status),
            task?.StopCode is { } stop ? DbValues.StopCode.ToDb(stop) : Text(lastStop, "code"),
            task?.StopReason ?? Text(lastStop, "message"),
            details is null
                ? null
                : new EvalCaseDetailsDto(
                    details.ScopeViolations, details.OldTestsOutput, details.HiddenTestsOutput,
                    [.. details.MutantsMissed.Select(m => new EvalMissedMutantDto(m.Name, m.ExitCode))]),
            entries);
    }

    private static async Task<List<EvalStoryEntryDto>> EntriesAsync(
        long taskId, IReadOnlyList<TaskEvent> events, HumanActionRepository steps, AcceptanceReportRepository reports, ApiReadRepository reads,
        CancellationToken cancellationToken)
    {
        var runs = await steps.ListStepRunsAsync(taskId, cancellationToken);
        var acceptance = await reports.ListAsync(taskId, cancellationToken);
        var tokens = await reads.StepTokensAsync(taskId, cancellationToken);
        return Entries(runs, events, acceptance, tokens);
    }

    /// <summary>The task's step runs and human actions in the order they happened, each with what it said.</summary>
    public static List<EvalStoryEntryDto> Entries(
        IReadOnlyList<StepRun> runs, IReadOnlyList<TaskEvent> events, IReadOnlyList<AcceptanceReportRow> acceptance, IReadOnlyDictionary<long, long> tokens)
    {
        var entries = new List<(DateTimeOffset At, EvalStoryEntryDto Entry)>();
        foreach (var run in runs)
        {
            var result = run.ResultJson is null ? null : JsonNode.Parse(run.ResultJson) as JsonObject;
            (string? Summary, List<string> Points, List<RemarkDto> Remarks) said = run.Step.Kind switch
            {
                StepKind.Planning => (Text(result, "summary"), Strings(result, "steps"), []),
                StepKind.Implement => (Text(result, "summary"), Strings(result, "files_changed"), []),
                StepKind.WriteTests => (Text(result, "summary"), Tests(result), []),
                StepKind.Critic => (Text(result, "summary"), [], TaskViews.Remarks(result)),
                StepKind.Judge => (Text(result, "rationale"), [], []),
                StepKind.SecurityReview => (Text(result, "summary"), [], Findings(result)),
                StepKind.ReleaseNotes => (Text(result, "title"), Strings(result, "notes"), []),
                StepKind.Acceptance => Acceptance(acceptance.FirstOrDefault(r => r.StepRunId == run.Id)),
                StepKind.Custom => (Text(result, "summary"), Text(result, "details") is { } text ? [text] : [], []),
                _ => (Text(result, "summary"), [], []),
            };
            var questions = run.Step.Kind == StepKind.Refinement ? Questions(result, Answers(run, events)) : [];
            var started = run.StartedAt ?? run.CreatedAt;
            entries.Add((started, new EvalStoryEntryDto(
                TaskViews.Id(run.Id), DbValues.StepKind.ToDb(run.Step.Kind), run.Name, DbValues.Executor.ToDb(run.Executor), run.Model,
                TaskViews.State(run.Status), run.Round, run.Fix, run.Attempt, TaskViews.Ms(run.StartedAt), TaskViews.Ms(run.FinishedAt),
                tokens.GetValueOrDefault(run.Id), run.Verdict, said.Summary, said.Points, said.Remarks, questions, run.Error)));
        }

        foreach (var action in events.Where(e => Events.Contains(e.Kind)))
        {
            var detail = action.DetailJson is null ? null : JsonNode.Parse(action.DetailJson) as JsonObject;
            var summary = Text(detail, "comment") ?? Text(detail, "hint") ?? Text(detail, "message");
            var verdict = Text(detail, "action") is { } decided
                ? detail?["round"] is JsonValue round && round.TryGetValue<int>(out var number) ? $"{decided} {number}" : decided
                : Text(detail, "code");
            entries.Add((action.At, new EvalStoryEntryDto(
                $"event-{action.Id}", "event", action.Kind, DbValues.EventActor.ToDb(action.Actor), null, "done", null, null, 1,
                TaskViews.Ms(action.At), TaskViews.Ms(action.At), 0, verdict, summary, [], [], [], null)));
        }

        return [.. entries.OrderBy(e => e.At).ThenBy(e => e.Entry.Id, StringComparer.Ordinal).Select(e => e.Entry)];
    }

    /// <summary>The answers given after a refinement run asked: the first answer action once it ended.</summary>
    private static JsonObject? Answers(StepRun run, IReadOnlyList<TaskEvent> events) =>
        events.Where(e => e.Kind == "answer_questions" && e.DetailJson is not null && e.At >= (run.FinishedAt ?? run.CreatedAt))
            .Select(e => JsonNode.Parse(e.DetailJson!)?["answers"] as JsonObject)
            .FirstOrDefault(a => a is not null);

    private static List<EvalStoryQuestionDto> Questions(JsonObject? result, JsonObject? answers) =>
        result?["questions"] is JsonArray questions
            ? [.. questions.OfType<JsonObject>().Select(q => new EvalStoryQuestionDto(
                Text(q, "text") ?? "", Text(q, "id") is { } id ? Text(answers, id) : null))]
            : [];

    /// <summary>The gates that failed, each with what it said, and the blocking findings among them.</summary>
    private static (string?, List<string>, List<RemarkDto>) Acceptance(AcceptanceReportRow? report)
    {
        if (report is null)
        {
            return (null, [], []);
        }

        var failed = AcceptanceViews.ToDto(report).Gates.Where(g => g.Status == "fail").ToList();
        return (
            null,
            [.. failed.Select(g => string.IsNullOrWhiteSpace(g.Detail) ? g.Name : $"{g.Name}: {g.Detail}")],
            [.. failed.SelectMany(g => g.Findings ?? []).Where(f => f.Blocking).Select(f => new RemarkDto(f.Severity, $"{f.Rule}: {f.Message}", f.File, f.Line))]);
    }

    private static List<RemarkDto> Findings(JsonObject? result) =>
        result?["findings"] is JsonArray findings
            ? [.. findings.OfType<JsonObject>().Select(f => new RemarkDto(
                Text(f, "severity") ?? "medium", Text(f, "text") ?? "", Text(f, "file"),
                f["line"] is JsonValue line && line.TryGetValue<int>(out var at) ? at : null))]
            : [];

    private static List<string> Tests(JsonObject? result) =>
        result?["tests"] is JsonArray tests
            ? [.. tests.OfType<JsonObject>().Select(t => Text(t, "file") is { } file ? $"{Text(t, "name")} ({file})" : Text(t, "name") ?? "")]
            : [];

    private static List<string> Strings(JsonObject? result, string name) =>
        result?[name] is JsonArray items ? [.. items.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var text) ? text : null).OfType<string>()] : [];

    private static string? Text(JsonObject? node, string name) => TaskViews.Text(node, name);
}

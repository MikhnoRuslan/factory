using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Risk;
using Factory.Workspace;

namespace Factory.Api.Api;

/// <summary>
/// Shapes a task for the UI (T-021): its steps with their tokens, and what a waiting task asks the human, from the
/// raw <c>waiting_json</c> the Orchestrator stores (the step that asked and its result).
/// </summary>
public sealed class TaskViews(TaskRepository tasks, HumanActionRepository steps, ApiReadRepository reads, WorkspaceManager git)
{
    private static readonly string[] PlanFields = ["summary", "steps", "files", "risks", "split", "rationale", "sources", "drafts"];

    /// <summary>Most round diffs kept: a STOP offers up to five rounds, so this covers hundreds of stopped tasks.</summary>
    private const int MaxCachedDiffs = 2048;

    // A round's diff is between two commits and never changes, while git takes a noticeable time per call and the task
    // list shapes every stopped task on each read. The oldest diffs go first when the cache is full.
    private readonly ConcurrentDictionary<(long Task, string From, string To), string> _diffs = new();
    private readonly ConcurrentQueue<(long Task, string From, string To)> _diffOrder = new();

    public static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    public static long ParseId(string id, string code) =>
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : throw ApiException.NotFound(code, id);

    public static long? Ms(DateTimeOffset? at) => at?.ToUnixTimeMilliseconds();

    public async Task<TaskDto> ViewAsync(FactoryTask task, QueueReasonDto? queueReason, CancellationToken cancellationToken)
    {
        var runs = await steps.ListStepRunsAsync(task.Id, cancellationToken);
        var tokens = await reads.StepTokensAsync(task.Id, cancellationToken);
        var filesVersions = await reads.StepFilesVersionsAsync(task.Id, cancellationToken);
        var events = await tasks.ListEventsAsync(task.Id, cancellationToken);

        var views = runs.Select(r => new StepRunDto(
            Id(r.Id), DbValues.StepKind.ToDb(r.Step.Kind), r.Name, DbValues.Executor.ToDb(r.Executor), r.Model, State(r.Status),
            r.Round, r.Fix, Ms(r.StartedAt ?? (r.Status == StepRunStatus.Queued ? null : r.CreatedAt)), Ms(r.FinishedAt),
            tokens.GetValueOrDefault(r.Id), r.Verdict, filesVersions.TryGetValue(r.Id, out var files) ? files : null)).ToList();


        // Plan approval is a human gate, not a queued step: the journal says when a plan was approved.
        foreach (var approved in events.Where(e => e.Kind == "approve_plan"))
        {
            views.Add(new StepRunDto($"approval-{approved.Id}", "plan_approval", "Plan approval", "human", null, "done", null, null,
                Ms(approved.At), Ms(approved.At), 0, "approved"));
        }

        // A STOP decision is not a step either; the journal records which round the human took or that they restarted.
        foreach (var decided in events.Where(e => e.Kind == "resolve_stop" && e.DetailJson is not null))
        {
            var detail = JsonNode.Parse(decided.DetailJson!) as JsonObject;
            var verdict = Text(detail, "action") switch
            {
                "take_round" when detail?["round"] is JsonValue round && round.TryGetValue<int>(out var number) => $"took round {number}",
                "restart" => "restart with a hint",
                _ => null,
            };
            views.Add(new StepRunDto($"decision-{decided.Id}", "judge", "Human decision", "human", null, "done", null, null,
                Ms(decided.At), Ms(decided.At), 0, verdict));
        }

        if (task.WaitingKind == WaitingKind.PlanApproval)
        {
            views.Add(new StepRunDto("approval-waiting", "plan_approval", "Plan approval", "human", null, "waiting", null, null,
                Ms(task.WaitingSince), null, 0, null));
        }

        var ordered = views.OrderBy(v => v.StartedAt ?? long.MaxValue).ThenBy(v => v.Id, StringComparer.Ordinal).ToList();
        return new TaskDto(
            Id(task.Id), task.Title, task.Description, Id(task.ProjectId), DbValues.TaskSource.ToDb(task.Source),
            DbValues.TaskStatus.ToDb(task.Status), Ms(task.CreatedAt)!.Value, Ms(task.UpdatedAt)!.Value, task.CriticRound, task.FixCount,
            ordered, await WaitingAsync(task, runs, events, cancellationToken), task.Status == FactoryTaskStatus.Queued ? queueReason : null,
            task.Outcome is { } outcome ? DbValues.TaskOutcome.ToDb(outcome) : null, task.StopReason, task.PrUrl, task.ExternalRef,
            task.StopCode is { } stop ? DbValues.StopCode.ToDb(stop) : null, task.Branch ?? task.BranchRequest, Risk(task));
    }

    /// <summary>The risk of the task's change as the task screen shows it (T-041).</summary>
    internal static RiskDto? Risk(FactoryTask task) => RiskAssessment.FromJson(task.RiskJson) is { } risk
        ? new RiskDto(RiskAssessment.ToKey(risk.Level), RiskAssessment.ToKey(risk.Size), risk.Lines, risk.Files,
            [.. risk.Reasons.Select(r => new RiskReasonDto(r.Code, RiskAssessment.ToKey(r.Level), r.Path, r.Rule))])
        : null;

    internal static string State(StepRunStatus status) => status switch
    {
        StepRunStatus.Running => "running",
        StepRunStatus.Succeeded => "done",
        StepRunStatus.Failed => "failed",
        StepRunStatus.Skipped or StepRunStatus.Cancelled => "skipped",
        _ => "todo",
    };

    private async Task<WaitingInfoDto?> WaitingAsync(FactoryTask task, IReadOnlyList<StepRun> runs, IReadOnlyList<TaskEvent> events, CancellationToken cancellationToken)
    {
        if (task.WaitingKind is not { } kind)
        {
            return null;
        }

        var waiting = task.WaitingJson is null ? new JsonObject() : JsonNode.Parse(task.WaitingJson) as JsonObject ?? [];
        var result = waiting["result"] as JsonObject;
        var since = Ms(task.WaitingSince ?? task.UpdatedAt)!.Value;
        var summary = Text(result, "summary") ?? "";
        var stepId = waiting["step_run_id"] is JsonValue asked && asked.TryGetValue<long>(out var askedId) ? Id(askedId) : null;
        return kind switch
        {
            WaitingKind.Answers => new WaitingInfoDto("answers", since, summary, Questions(result), StepId: stepId),
            WaitingKind.PlanApproval => new WaitingInfoDto("plan_approval", since, summary, Plan: Plan(result), StepId: stepId),
            WaitingKind.Stop => new WaitingInfoDto("stop", since, task.StopReason ?? Text(waiting["stop"] as JsonObject, "message") ?? "",
                Decision: await DecisionAsync(task, runs, events, cancellationToken)),
            _ => new WaitingInfoDto("pr_review", since, task.PrUrl ?? ""),
        };
    }

    private static List<QuestionDto> Questions(JsonObject? result) =>
        result?["questions"] is JsonArray questions
            ? [.. questions.OfType<JsonObject>().Select(q => new QuestionDto(Text(q, "id") ?? "", Text(q, "text") ?? ""))]
            : [];

    /// <summary>The plan fields the UI shows; learnings and memory citations stay internal.</summary>
    private static JsonObject Plan(JsonObject? result)
    {
        var plan = new JsonObject();
        foreach (var field in PlanFields)
        {
            if (result?[field] is { } value)
            {
                plan[field] = value.DeepClone();
            }
        }

        return plan;
    }

    /// <summary>The rounds as the human weighs them after a STOP: change, critic verdict, judge's opinion (ADR-0008).</summary>
    /// <remarks>
    /// Rounds are offered only where the Orchestrator lets a human take one (the critic rejected them all, or the judge
    /// could not choose) and only from the current attempt: a restart starts the rounds again.
    /// </remarks>
    private async Task<DecisionContextDto> DecisionAsync(
        FactoryTask task, IReadOnlyList<StepRun> runs, IReadOnlyList<TaskEvent> events, CancellationToken cancellationToken)
    {
        var restart = events.Where(e => e.Kind == "resolve_stop" && e.DetailJson is not null)
            .Select(e => JsonNode.Parse(e.DetailJson!)?["after_step_run"] is JsonValue after && after.TryGetValue<long>(out var id) ? id : 0)
            .DefaultIfEmpty(0)
            .Max();
        var done = runs.Where(r => r.Id > restart && r.Status == StepRunStatus.Succeeded && r.ResultJson is not null).ToList();
        var worktree = git.WorktreePath(task.ProjectId, task.Id);
        var rounds = new List<RoundSummaryDto>();
        var takeable = task.StopCode is StopCode.CriticRejected or StopCode.JudgeUndecided;
        for (var round = 1; takeable && round <= task.CriticRound; round++)
        {
            var commit = done.Where(r => r.Round == round && r.Fix is null && r.Step.Kind is StepKind.Implement or StepKind.WriteTests or StepKind.Custom)
                .Select(r => Text(JsonNode.Parse(r.ResultJson!) as JsonObject, "commit"))
                .LastOrDefault(c => c is not null);
            var critic = done.LastOrDefault(r => r.Step == StepRef.Critic && r.Round == round && r.Fix is null);
            if (commit is null || critic is null)
            {
                continue;
            }

            var diff = "";
            if (task.BaseCommit is { } baseCommit && task.Branch is { } branch && Directory.Exists(worktree))
            {
                try
                {
                    diff = await RoundDiffAsync(new TaskWorkspace(task.ProjectId, task.Id, worktree, branch, baseCommit), commit, cancellationToken);
                }
                catch (GitException)
                {
                    // The worktree was cleaned up; the round is still shown without its diff.
                }
            }

            var lines = diff.Split('\n');
            var verdict = JsonNode.Parse(critic.ResultJson!) as JsonObject;
            rounds.Add(new RoundSummaryDto(
                round, commit,
                lines.Count(l => l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal)),
                lines.Count(l => l.StartsWith('-') && !l.StartsWith("---", StringComparison.Ordinal)),
                diff,
                new CriticVerdictDto(Text(verdict, "verdict") ?? "reject", Remarks(verdict))));
        }

        var judge = done.LastOrDefault(r => r.Step == StepRef.Judge) is { } judged ? JsonNode.Parse(judged.ResultJson!) as JsonObject : null;
        return new DecisionContextDto(
            task.StopReason ?? "",
            rounds,
            new JudgeDto(Text(judge, "verdict") ?? "undecided", Text(judge, "rationale") ?? "",
                judge?["preferred_round"] is JsonValue preferred && preferred.TryGetValue<int>(out var number) ? number : null));
    }

    private async Task<string> RoundDiffAsync(TaskWorkspace workspace, string commit, CancellationToken cancellationToken)
    {
        var key = (workspace.TaskId, workspace.BaseCommit, commit);
        if (_diffs.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var diff = await git.DiffAsync(workspace, workspace.BaseCommit, commit, cancellationToken);
        if (_diffs.TryAdd(key, diff))
        {
            _diffOrder.Enqueue(key);
            while (_diffs.Count > MaxCachedDiffs && _diffOrder.TryDequeue(out var oldest))
            {
                _diffs.TryRemove(oldest, out _);
            }
        }

        return diff;
    }

    internal static List<RemarkDto> Remarks(JsonObject? verdict) =>
        verdict?["remarks"] is JsonArray remarks
            ? [.. remarks.OfType<JsonObject>().Select(r => new RemarkDto(
                Text(r, "severity") ?? "low", Text(r, "text") ?? "", Text(r, "file"),
                r["line"] is JsonValue line && line.TryGetValue<int>(out var at) ? at : null))]
            : [];

    internal static string? Text(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

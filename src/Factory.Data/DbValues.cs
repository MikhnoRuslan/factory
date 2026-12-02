using System.Collections.Frozen;
using Factory.Domain;
using Factory.Domain.Limits;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;

namespace Factory.Data;

/// <summary>
/// Two-way map between a domain enum and the text the schema stores. Spelled out per value so a C# rename cannot
/// silently change stored data; the values must match the CHECK constraints in the migrations.
/// </summary>
public sealed class DbValueMap<T>
    where T : struct, Enum
{
    private readonly FrozenDictionary<T, string> _toDb;
    private readonly FrozenDictionary<string, T> _fromDb;

    public DbValueMap(IReadOnlyDictionary<T, string> values)
    {
        var missing = Enum.GetValues<T>().Where(v => !values.ContainsKey(v)).ToList();
        if (missing.Count > 0)
        {
            throw new ArgumentException($"{typeof(T).Name}: no database value for {string.Join(", ", missing)}.", nameof(values));
        }

        _toDb = values.ToFrozenDictionary();
        _fromDb = values.ToFrozenDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);
    }

    public IEnumerable<string> DbValues => _toDb.Values;

    public string ToDb(T value) => _toDb[value];

    public T FromDb(string value) =>
        _fromDb.TryGetValue(value, out var result)
            ? result
            : throw new InvalidOperationException($"Unknown {typeof(T).Name} value '{value}' in the database.");
}

public static class DbValues
{
    public static readonly DbValueMap<Scm> Scm = new(new Dictionary<Scm, string>
    {
        [Domain.Scm.GitHub] = "github",
        [Domain.Scm.Bitbucket] = "bitbucket",
    });

    public static readonly DbValueMap<ProfileSource> ProfileSource = new(new Dictionary<ProfileSource, string>
    {
        [Domain.ProfileSource.Default] = "default",
        [Domain.ProfileSource.Repo] = "repo",
        [Domain.ProfileSource.Ui] = "ui",
    });

    public static readonly DbValueMap<TaskSource> TaskSource = new(new Dictionary<TaskSource, string>
    {
        [Domain.TaskSource.Manual] = "manual",
        [Domain.TaskSource.Jira] = "jira",
        [Domain.TaskSource.GitHub] = "github",
    });

    public static readonly DbValueMap<FactoryTaskStatus> TaskStatus = new(new Dictionary<FactoryTaskStatus, string>
    {
        [FactoryTaskStatus.Queued] = "queued",
        [FactoryTaskStatus.Running] = "running",
        [FactoryTaskStatus.WaitingHuman] = "waiting_human",
        [FactoryTaskStatus.Paused] = "paused",
        [FactoryTaskStatus.Done] = "done",
        [FactoryTaskStatus.Stopped] = "stopped",
        [FactoryTaskStatus.Cancelled] = "cancelled",
    });

    public static readonly DbValueMap<WaitingKind> WaitingKind = new(new Dictionary<WaitingKind, string>
    {
        [Domain.WaitingKind.Answers] = "answers",
        [Domain.WaitingKind.PlanApproval] = "plan_approval",
        [Domain.WaitingKind.Stop] = "stop",
        [Domain.WaitingKind.PrReview] = "pr_review",
    });

    public static readonly DbValueMap<TaskOutcome> TaskOutcome = new(new Dictionary<TaskOutcome, string>
    {
        [Domain.TaskOutcome.Merged] = "merged",
        [Domain.TaskOutcome.PrOpen] = "pr_open",
        [Domain.TaskOutcome.BranchReady] = "branch_ready",
        [Domain.TaskOutcome.Stopped] = "stopped",
        [Domain.TaskOutcome.Cancelled] = "cancelled",
    });

    public static readonly DbValueMap<EventActor> EventActor = new(new Dictionary<EventActor, string>
    {
        [Domain.EventActor.Orchestrator] = "orchestrator",
        [Domain.EventActor.Worker] = "worker",
        [Domain.EventActor.Human] = "human",
        [Domain.EventActor.System] = "system",
    });

    public static readonly DbValueMap<StopCode> StopCode = new(new Dictionary<StopCode, string>
    {
        [Domain.Pipeline.StopCode.CriticRejected] = "critic_rejected",
        [Domain.Pipeline.StopCode.JudgeUndecided] = "judge_undecided",
        [Domain.Pipeline.StopCode.FixesExhausted] = "fixes_exhausted",
        [Domain.Pipeline.StopCode.CustomStepFailed] = "custom_step_failed",
        [Domain.Pipeline.StopCode.StepFailed] = "step_failed",
    });

    public static readonly DbValueMap<StepKind> StepKind = new(new Dictionary<StepKind, string>
    {
        [Domain.Pipeline.StepKind.Refinement] = "refinement",
        [Domain.Pipeline.StepKind.Planning] = "planning",
        [Domain.Pipeline.StepKind.PlanApproval] = "plan_approval",
        [Domain.Pipeline.StepKind.Implement] = "implement",
        [Domain.Pipeline.StepKind.WriteTests] = "write_tests",
        [Domain.Pipeline.StepKind.Critic] = "critic",
        [Domain.Pipeline.StepKind.Judge] = "judge",
        [Domain.Pipeline.StepKind.Acceptance] = "acceptance",
        [Domain.Pipeline.StepKind.SecurityReview] = "security_review",
        [Domain.Pipeline.StepKind.ReleaseNotes] = "release_notes",
        [Domain.Pipeline.StepKind.Publish] = "publish",
        [Domain.Pipeline.StepKind.Custom] = "custom",
    });

    public static readonly DbValueMap<Executor> Executor = new(new Dictionary<Executor, string>
    {
        [Domain.Pipeline.Executor.Claude] = "claude",
        [Domain.Pipeline.Executor.Codex] = "codex",
        [Domain.Pipeline.Executor.Tool] = "tool",
        [Domain.Pipeline.Executor.Human] = "human",
        [Domain.Pipeline.Executor.Orchestrator] = "orchestrator",
    });

    public static readonly DbValueMap<Effort> Effort = new(new Dictionary<Effort, string>
    {
        [Domain.Profiles.Effort.Low] = "low",
        [Domain.Profiles.Effort.Medium] = "medium",
        [Domain.Profiles.Effort.High] = "high",
        [Domain.Profiles.Effort.Xhigh] = "xhigh",
    });

    public static readonly DbValueMap<StepRunStatus> StepRunStatus = new(new Dictionary<StepRunStatus, string>
    {
        [Domain.StepRunStatus.Queued] = "queued",
        [Domain.StepRunStatus.Running] = "running",
        [Domain.StepRunStatus.Succeeded] = "succeeded",
        [Domain.StepRunStatus.Failed] = "failed",
        [Domain.StepRunStatus.Skipped] = "skipped",
        [Domain.StepRunStatus.Cancelled] = "cancelled",
    });

    public static readonly DbValueMap<HumanActionKind> HumanActionKind = new(new Dictionary<HumanActionKind, string>
    {
        [Domain.HumanActionKind.AnswerQuestions] = "answer_questions",
        [Domain.HumanActionKind.ApprovePlan] = "approve_plan",
        [Domain.HumanActionKind.RequestPlanChanges] = "request_plan_changes",
        [Domain.HumanActionKind.ResolveStop] = "resolve_stop",
        [Domain.HumanActionKind.Pause] = "pause",
        [Domain.HumanActionKind.Resume] = "resume",
        [Domain.HumanActionKind.Cancel] = "cancel",
    });

    public static readonly DbValueMap<HumanActionResult> HumanActionResult = new(new Dictionary<HumanActionResult, string>
    {
        [Domain.HumanActionResult.Applied] = "applied",
        [Domain.HumanActionResult.Rejected] = "rejected",
    });

    public static readonly DbValueMap<LimitStatus> LimitStatus = new(new Dictionary<LimitStatus, string>
    {
        [Domain.Limits.LimitStatus.Allowed] = "allowed",
        [Domain.Limits.LimitStatus.NearLimit] = "near_limit",
        [Domain.Limits.LimitStatus.Blocked] = "blocked",
    });
}

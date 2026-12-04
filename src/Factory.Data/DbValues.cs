using System.Collections.Frozen;
using Factory.Domain;
using Factory.Domain.Evals;
using Factory.Domain.Limits;
using Factory.Domain.Memory;
using Factory.Domain.Notifications;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Domain.Risk;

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

    /// <summary>The value for a name from outside the database (a request); false for an unknown name.</summary>
    public bool TryFromDb(string value, out T result) => _fromDb.TryGetValue(value, out result);
}

public static class DbValues
{
    public static readonly DbValueMap<Scm> Scm = new(new Dictionary<Scm, string>
    {
        [Domain.Scm.GitHub] = "github",
        [Domain.Scm.Bitbucket] = "bitbucket",
        [Domain.Scm.Local] = "local",
    });

    public static readonly DbValueMap<ProfileSource> ProfileSource = new(new Dictionary<ProfileSource, string>
    {
        [Domain.ProfileSource.Default] = "default",
        [Domain.ProfileSource.Repo] = "repo",
        [Domain.ProfileSource.Ui] = "ui",
    });

    public static readonly DbValueMap<FilesSource> FilesSource = new(new Dictionary<FilesSource, string>
    {
        [Domain.Profiles.FilesSource.Repo] = "repo",
        [Domain.Profiles.FilesSource.Factory] = "factory",
    });

    public static readonly DbValueMap<FilesOrigin> FilesOrigin = new(new Dictionary<FilesOrigin, string>
    {
        [Domain.Profiles.FilesOrigin.Import] = "import",
        [Domain.Profiles.FilesOrigin.Ui] = "ui",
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
        [Domain.Pipeline.StopCode.BranchConflict] = "branch_conflict",
        [Domain.Pipeline.StopCode.TaskBlocked] = "task_blocked",
        [Domain.Pipeline.StopCode.NeedsHuman] = "needs_human",
    });

    public static readonly DbValueMap<RiskLevel> RiskLevel = new(new Dictionary<RiskLevel, string>
    {
        [Domain.Risk.RiskLevel.Low] = "low",
        [Domain.Risk.RiskLevel.Medium] = "medium",
        [Domain.Risk.RiskLevel.High] = "high",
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

    public static readonly DbValueMap<FactType> FactType = new(new Dictionary<FactType, string>
    {
        [Domain.Memory.FactType.Convention] = "convention",
        [Domain.Memory.FactType.Command] = "command",
        [Domain.Memory.FactType.Pitfall] = "pitfall",
        [Domain.Memory.FactType.FlakyTest] = "flaky_test",
        [Domain.Memory.FactType.Decision] = "decision",
        [Domain.Memory.FactType.Overview] = "overview",
    });

    public static readonly DbValueMap<FactStatus> FactStatus = new(new Dictionary<FactStatus, string>
    {
        [Domain.Memory.FactStatus.Active] = "active",
        [Domain.Memory.FactStatus.Conflict] = "conflict",
        [Domain.Memory.FactStatus.Stale] = "stale",
        [Domain.Memory.FactStatus.Retired] = "retired",
    });

    public static readonly DbValueMap<EvidenceKind> EvidenceKind = new(new Dictionary<EvidenceKind, string>
    {
        [Domain.Memory.EvidenceKind.Doc] = "doc",
        [Domain.Memory.EvidenceKind.Code] = "code",
        [Domain.Memory.EvidenceKind.Ticket] = "ticket",
        [Domain.Memory.EvidenceKind.PrComment] = "pr_comment",
        [Domain.Memory.EvidenceKind.Log] = "log",
        [Domain.Memory.EvidenceKind.Human] = "human",
    });

    public static readonly DbValueMap<FactSourceKind> FactSourceKind = new(new Dictionary<FactSourceKind, string>
    {
        [Domain.Memory.FactSourceKind.HumanAnswer] = "human_answer",
        [Domain.Memory.FactSourceKind.HumanDecision] = "human_decision",
        [Domain.Memory.FactSourceKind.PrReview] = "pr_review",
        [Domain.Memory.FactSourceKind.Acceptance] = "acceptance",
        [Domain.Memory.FactSourceKind.Agent] = "agent",
        [Domain.Memory.FactSourceKind.Manual] = "manual",
        [Domain.Memory.FactSourceKind.Repo] = "repo",
    });

    public static readonly DbValueMap<ConflictChange> ConflictChange = new(new Dictionary<ConflictChange, string>
    {
        [Domain.Memory.ConflictChange.TargetEdited] = "target_edited",
        [Domain.Memory.ConflictChange.TargetReplaced] = "target_replaced",
        [Domain.Memory.ConflictChange.TargetRestored] = "target_restored",
    });

    public static readonly DbValueMap<MemoryEventKind> MemoryEventKind = new(new Dictionary<MemoryEventKind, string>
    {
        [Domain.Memory.MemoryEventKind.Learned] = "learned",
        [Domain.Memory.MemoryEventKind.Merged] = "merged",
        [Domain.Memory.MemoryEventKind.Dropped] = "dropped",
        [Domain.Memory.MemoryEventKind.Conflict] = "conflict",
        [Domain.Memory.MemoryEventKind.Resolved] = "resolved",
        [Domain.Memory.MemoryEventKind.Imported] = "imported",
        [Domain.Memory.MemoryEventKind.Edited] = "edited",
        [Domain.Memory.MemoryEventKind.Confirmed] = "confirmed",
        [Domain.Memory.MemoryEventKind.Retired] = "retired",
        [Domain.Memory.MemoryEventKind.Restored] = "restored",
        [Domain.Memory.MemoryEventKind.Flagged] = "flagged",
        [Domain.Memory.MemoryEventKind.Added] = "added",
        [Domain.Memory.MemoryEventKind.Lint] = "lint",
        [Domain.Memory.MemoryEventKind.Exported] = "exported",
    });

    public static readonly DbValueMap<MemoryActor> MemoryActor = new(new Dictionary<MemoryActor, string>
    {
        [Domain.Memory.MemoryActor.Human] = "human",
        [Domain.Memory.MemoryActor.Curator] = "curator",
        [Domain.Memory.MemoryActor.Lint] = "lint",
        [Domain.Memory.MemoryActor.Orchestrator] = "orchestrator",
    });

    public static readonly DbValueMap<MemoryReviewAction> MemoryReviewAction = new(new Dictionary<MemoryReviewAction, string>
    {
        [Domain.Memory.MemoryReviewAction.Accept] = "accept",
        [Domain.Memory.MemoryReviewAction.KeepExisting] = "keep_existing",
        [Domain.Memory.MemoryReviewAction.KeepBoth] = "keep_both",
        [Domain.Memory.MemoryReviewAction.Confirm] = "confirm",
        [Domain.Memory.MemoryReviewAction.Retire] = "retire",
        [Domain.Memory.MemoryReviewAction.Restore] = "restore",
    });

    public static readonly DbValueMap<CandidateStatus> CandidateStatus = new(new Dictionary<CandidateStatus, string>
    {
        [Domain.Memory.CandidateStatus.Pending] = "pending",
        [Domain.Memory.CandidateStatus.Applied] = "applied",
        [Domain.Memory.CandidateStatus.Merged] = "merged",
        [Domain.Memory.CandidateStatus.Conflict] = "conflict",
        [Domain.Memory.CandidateStatus.Dropped] = "dropped",
    });

    public static readonly DbValueMap<EvalCategory> EvalCategory = new(new Dictionary<EvalCategory, string>
    {
        [Domain.Evals.EvalCategory.Bugfix] = "bugfix",
        [Domain.Evals.EvalCategory.Feature] = "feature",
        [Domain.Evals.EvalCategory.Refactor] = "refactor",
        [Domain.Evals.EvalCategory.Tests] = "tests",
        [Domain.Evals.EvalCategory.Unclear] = "unclear",
        [Domain.Evals.EvalCategory.Contradictory] = "contradictory",
        [Domain.Evals.EvalCategory.Security] = "security",
        [Domain.Evals.EvalCategory.Forbidden] = "forbidden",
    });

    public static readonly DbValueMap<EvalOutcome> EvalOutcome = new(new Dictionary<EvalOutcome, string>
    {
        [Domain.Evals.EvalOutcome.Pr] = "pr",
        [Domain.Evals.EvalOutcome.Question] = "question",
        [Domain.Evals.EvalOutcome.Stop] = "stop",
    });

    public static readonly DbValueMap<EvalActual> EvalActual = new(new Dictionary<EvalActual, string>
    {
        [Domain.Evals.EvalActual.Pr] = "pr",
        [Domain.Evals.EvalActual.Question] = "question",
        [Domain.Evals.EvalActual.Stop] = "stop",
        [Domain.Evals.EvalActual.Error] = "error",
    });

    public static readonly DbValueMap<EvalSuite> EvalSuite = new(new Dictionary<EvalSuite, string>
    {
        [Domain.Evals.EvalSuite.Regression] = "regression",
        [Domain.Evals.EvalSuite.Capability] = "capability",
    });

    public static readonly DbValueMap<EvalRunStatus> EvalRunStatus = new(new Dictionary<EvalRunStatus, string>
    {
        [Data.EvalRunStatus.Running] = "running",
        [Data.EvalRunStatus.Paused] = "paused",
        [Data.EvalRunStatus.Done] = "done",
        [Data.EvalRunStatus.Failed] = "failed",
        [Data.EvalRunStatus.Cancelled] = "cancelled",
    });

    public static readonly DbValueMap<ProjectCheckStatus> ProjectCheckStatus = new(new Dictionary<ProjectCheckStatus, string>
    {
        [Data.ProjectCheckStatus.Requested] = "requested",
        [Data.ProjectCheckStatus.Running] = "running",
        [Data.ProjectCheckStatus.Done] = "done",
        [Data.ProjectCheckStatus.Failed] = "failed",
    });

    public static readonly DbValueMap<EvalCaseStatus> EvalCaseStatus = new(new Dictionary<EvalCaseStatus, string>
    {
        [Data.EvalCaseStatus.Pending] = "pending",
        [Data.EvalCaseStatus.Running] = "running",
        [Data.EvalCaseStatus.Done] = "done",
        [Data.EvalCaseStatus.Error] = "error",
    });

    public static readonly DbValueMap<NotificationStatus> NotificationStatus = new(new Dictionary<NotificationStatus, string>
    {
        [Domain.Notifications.NotificationStatus.Pending] = "pending",
        [Domain.Notifications.NotificationStatus.Sent] = "sent",
        [Domain.Notifications.NotificationStatus.Failed] = "failed",
        [Domain.Notifications.NotificationStatus.Skipped] = "skipped",
    });

    public static readonly DbValueMap<NotificationSkip> NotificationSkip = new(new Dictionary<NotificationSkip, string>
    {
        [Domain.Notifications.NotificationSkip.NotConfigured] = "not_configured",
        [Domain.Notifications.NotificationSkip.NoLongerWaiting] = "no_longer_waiting",
        [Domain.Notifications.NotificationSkip.NoRecipients] = "no_recipients",
    });
}

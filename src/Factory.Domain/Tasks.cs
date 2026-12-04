using Factory.Domain.Pipeline;
using Factory.Domain.Risk;

namespace Factory.Domain;

public enum TaskSource
{
    Manual,
    Jira,
    GitHub,
}

/// <remarks>Named FactoryTaskStatus to stay clear of <see cref="System.Threading.Tasks.TaskStatus"/>.</remarks>
public enum FactoryTaskStatus
{
    Queued,
    Running,
    WaitingHuman,
    Paused,
    Done,
    Stopped,
    Cancelled,
}

public enum WaitingKind
{
    Answers,
    PlanApproval,
    Stop,
    PrReview,
}

public enum TaskOutcome
{
    Merged,
    PrOpen,

    /// <summary>Acceptance passed and the branch is pushed, but Publish PR is off in the profile.</summary>
    BranchReady,
    Stopped,
    Cancelled,
}

/// <summary>A task as stored in Factory DB. Step runs, logs and reports are read separately.</summary>
public sealed record FactoryTask
{
    public required long Id { get; init; }
    public required long ProjectId { get; init; }
    public required TaskSource Source { get; init; }

    /// <summary>Ticket key or issue reference; null for manual tasks.</summary>
    public string? ExternalRef { get; init; }

    public required string Title { get; init; }
    public required string Description { get; init; }
    public required FactoryTaskStatus Status { get; init; }
    public string? NextStep { get; init; }
    public WaitingKind? WaitingKind { get; init; }

    /// <summary>What the human is asked (questions, plan, decision), as JSON.</summary>
    public string? WaitingJson { get; init; }

    public DateTimeOffset? WaitingSince { get; init; }
    public bool PauseRequested { get; init; }
    public int CriticRound { get; init; }
    public int FixCount { get; init; }
    public bool InFix { get; init; }

    /// <summary>The task went back to Planning once instead of a STOP (T-038); the next such STOP waits for a human.</summary>
    public bool Replanned { get; init; }
    public int? ProfileVersion { get; init; }
    /// <summary>The task's branch, chosen with its base commit (T-047); null before the first step.</summary>
    public string? Branch { get; init; }
    public string? BaseCommit { get; init; }

    /// <summary>The branch name the author of a manual task asked for; the task gets it, or it with a suffix when taken.</summary>
    public string? BranchRequest { get; init; }

    /// <summary>The commit the factory last pushed to the task branch: the next push expects the remote to still have it.</summary>
    public string? PushedCommit { get; init; }
    public TaskOutcome? Outcome { get; init; }
    public StopCode? StopCode { get; init; }

    /// <summary>The critic round the judge or a human took; acceptance and publish work on its commit.</summary>
    public int? ChosenRound { get; init; }

    /// <summary>
    /// The commit the worktree must be moved to before the next step: the taken round's commit, or the base commit
    /// after a restart. Cleared once the worktree is there.
    /// </summary>
    public string? ResetTo { get; init; }

    /// <summary>The stop message for logs; the UI renders <see cref="StopCode"/>.</summary>
    public string? StopReason { get; init; }
    public string? PrUrl { get; init; }

    /// <summary>The highest risk level the task's change was assessed at (T-041); null before the first step that writes code.</summary>
    public RiskLevel? RiskLevel { get; init; }

    /// <summary>The assessment behind <see cref="RiskLevel"/>, as JSON (<see cref="RiskAssessment"/>).</summary>
    public string? RiskJson { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
}

/// <param name="CreatedBy">Who created a manual task (T-025): the signed-in user, or <c>local</c> without sign-in.</param>
/// <param name="Branch">The branch a manual task asks for (T-047); null gives it <c>factory/&lt;task&gt;</c>.</param>
public sealed record NewTask(
    long ProjectId, TaskSource Source, string? ExternalRef, string Title, string Description, string? CreatedBy = null, string? Branch = null);

public enum EventActor
{
    Orchestrator,
    Worker,
    Human,
    System,
}

/// <summary>An entry of the append-only task journal.</summary>
public sealed record TaskEvent(
    long Id,
    long TaskId,
    DateTimeOffset At,
    string Kind,
    EventActor Actor,
    long? StepRunId,
    string? DetailJson);

public enum StepRunStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Skipped,
    Cancelled,
}

/// <summary>One logical step of a task, as the queue holds it.</summary>
public sealed record StepRun
{
    public required long Id { get; init; }
    public required long TaskId { get; init; }
    public required StepRef Step { get; init; }
    public required string Name { get; init; }
    public required Executor Executor { get; init; }
    public string? Model { get; init; }
    public Profiles.Effort? Effort { get; init; }
    public required StepRunStatus Status { get; init; }
    public int? Round { get; init; }
    public int? Fix { get; init; }
    public required int Attempt { get; init; }
    public string? Verdict { get; init; }
    public string? ResultJson { get; init; }
    public string? Error { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
}

public enum HumanActionKind
{
    AnswerQuestions,
    ApprovePlan,
    RequestPlanChanges,
    ResolveStop,
    Pause,
    Resume,
    Cancel,
}

public enum HumanActionResult
{
    Applied,
    Rejected,
}

/// <summary>What a human did to a task; the Orchestrator applies each action once, in order.</summary>
public sealed record HumanAction(
    long Id,
    long TaskId,
    HumanActionKind Kind,
    string? PayloadJson,
    string Actor,
    DateTimeOffset At,
    DateTimeOffset? ConsumedAt,
    HumanActionResult? Result,
    string? Error);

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
    public int? ProfileVersion { get; init; }
    public string? Branch { get; init; }
    public string? BaseCommit { get; init; }
    public TaskOutcome? Outcome { get; init; }
    public string? StopReason { get; init; }
    public string? PrUrl { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
}

public sealed record NewTask(long ProjectId, TaskSource Source, string? ExternalRef, string Title, string Description);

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

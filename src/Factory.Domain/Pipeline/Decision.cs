namespace Factory.Domain.Pipeline;

/// <summary>Routing state of a task; stored in the tasks table (critic_round, fix_count, in_fix).</summary>
public sealed record RouteState(TaskSource Source, int CriticRound, int FixCount, bool InFix)
{
    public static RouteState New(TaskSource source) => new(source, 0, 0, false);
}

public enum StopCode
{
    /// <summary>The critic rejected every round and the judge is off.</summary>
    CriticRejected,

    /// <summary>The judge could not pick a round.</summary>
    JudgeUndecided,

    /// <summary>Acceptance (or the critic during a fix) failed after the last fix attempt.</summary>
    FixesExhausted,

    /// <summary>A custom step outside the acceptance stage failed.</summary>
    CustomStepFailed,
}

/// <summary>Why a task stopped; the UI renders it from the code, the message is for logs.</summary>
public sealed record StopReason(StopCode Code, string Message);

/// <summary>What happens after a step: run the next one, wait for a human, finish, or stop for a human decision.</summary>
public abstract record Decision(RouteState State)
{
    public sealed record RunNext(StepRef Step, RouteState NewState) : Decision(NewState);

    /// <summary>Wait for a human; after the answer the task resumes at <paramref name="Resume"/>.</summary>
    public sealed record WaitHuman(WaitingKind Kind, StepRef Resume, RouteState NewState) : Decision(NewState);

    /// <summary>Route finished; <paramref name="Published"/> is false when Publish PR is off (a ready branch).</summary>
    public sealed record Done(bool Published, RouteState NewState) : Decision(NewState);

    public sealed record Stopped(StopReason Reason, RouteState NewState) : Decision(NewState);
}

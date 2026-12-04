using Factory.Domain.Risk;

namespace Factory.Domain.Pipeline;

/// <summary>
/// Routing state of a task; stored in the tasks table (critic_round, fix_count, in_fix, replanned, risk_level).
/// <paramref name="Replanned"/> is set once the task went back to Planning instead of a STOP (T-038): the next time it
/// stops for a human.
/// </summary>
/// <param name="Risk">The risk of the task's change so far (T-041); null before the first step that writes code.</param>
public sealed record RouteState(
    TaskSource Source, int CriticRound, int FixCount, bool InFix, bool Replanned = false, RiskLevel? Risk = null)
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

    /// <summary>
    /// Not a route decision: a step failed technically (crashed workers, errors) more times than allowed. The task
    /// ends, since there is no agent output to decide on.
    /// </summary>
    StepFailed,

    /// <summary>
    /// Not a route decision: the remote refused the push of the task branch because someone else created or moved a
    /// branch of that name since the factory chose it (T-047). The branch is not renamed silently: a PR may be open.
    /// </summary>
    BranchConflict,

    /// <summary>
    /// Refinement refused the task (T-037): it contradicts itself or the project's rules, or it needs paths the project
    /// forbids. A human restarts it with a clarification (from Refinement) or cancels it.
    /// </summary>
    TaskBlocked,

    /// <summary>
    /// Implement answered that a fix needs a human decision (T-037): another fix would not help, so the task stops
    /// at once instead of using up its fixes.
    /// </summary>
    NeedsHuman,
}

/// <summary>Why a task stopped; the UI renders it from the code, the message is for logs.</summary>
public sealed record StopReason(StopCode Code, string Message);

/// <summary>What happens after a step: run the next one, wait for a human, finish, or stop for a human decision.</summary>
public abstract record Decision(RouteState State)
{
    public sealed record RunNext(StepRef Step, RouteState NewState) : Decision(NewState)
    {
        /// <summary>
        /// The STOP this step replaces (T-038): the task goes back to Planning once, with its rounds and remarks, and
        /// the work starts again from the base commit.
        /// </summary>
        public StopReason? Instead { get; init; }
    }

    /// <summary>Wait for a human; after the answer the task resumes at <paramref name="Resume"/>.</summary>
    public sealed record WaitHuman(WaitingKind Kind, StepRef Resume, RouteState NewState) : Decision(NewState);

    /// <summary>Route finished; <paramref name="Published"/> is false when Publish PR is off (a ready branch).</summary>
    public sealed record Done(bool Published, RouteState NewState) : Decision(NewState);

    public sealed record Stopped(StopReason Reason, RouteState NewState) : Decision(NewState);
}

/// <summary>What a human decided after a STOP (the STOP screen): take a round, restart with a hint, or cancel.</summary>
public abstract record StopResolution
{
    /// <summary>Continue with the work of this critic round as if the judge had picked it.</summary>
    public sealed record TakeRound(int Round) : StopResolution;

    /// <summary>
    /// Start production again from Implement, with a hint for the agent; a task Refinement refused starts again from
    /// Refinement, the hint clarifying the task.
    /// </summary>
    public sealed record Restart(string Hint) : StopResolution;

    public sealed record Cancel : StopResolution;
}

namespace Factory.Domain.Pipeline;

public enum CustomStepKind
{
    /// <summary>Model and prompt; result by the common JSON schema.</summary>
    Agent,

    /// <summary>A script; result by exit code and report.</summary>
    Command,
}

/// <summary>What the route needs to know about a project's own step; how it runs lives in the profile (T-006).</summary>
public sealed record CustomStepDefinition(string Id, string Name, CustomStepKind Kind, Stage Stage, StepKind After, bool Enabled = true);

public enum HookTiming
{
    Pre,
    Post,
}

/// <summary>A script from <c>.factory/hooks/</c> that runs before or after a step (ADR-0014).</summary>
public sealed record StepHook(StepRef Step, HookTiming Timing, string Run);

/// <summary>
/// The parts of a project profile that shape the route. Fundamental steps (Refinement, Planning, Plan approval,
/// Implement, Acceptance) have no switch here, so they cannot be turned off.
/// </summary>
public sealed record PipelineOptions
{
    public bool WriteTests { get; init; } = true;
    public bool Critic { get; init; } = true;
    public bool Judge { get; init; } = true;

    /// <summary>A low-risk change goes without the judge (T-041): its last rejected round stops for a human.</summary>
    public bool SkipJudgeOnLowRisk { get; init; }

    /// <summary>Off: the task ends with a ready branch instead of a PR.</summary>
    public bool Publish { get; init; } = true;

    /// <summary>Critic rounds before the judge (ADR-0008).</summary>
    public int MaxRounds { get; init; } = 3;

    /// <summary>Fix attempts after failed acceptance, counted apart from critic rounds (ADR-0008).</summary>
    public int MaxFixes { get; init; } = 3;

    /// <summary>
    /// Before a STOP for rejected rounds, an undecided judge or exhausted fixes, go back to Planning once with the
    /// rounds and remarks (T-038); a second time the task stops for a human.
    /// </summary>
    public bool ReplanBeforeStop { get; init; }

    /// <summary>In profile order; steps with the same anchor run in this order.</summary>
    public IReadOnlyList<CustomStepDefinition> CustomSteps { get; init; } = [];

    /// <summary>In profile order; hooks of the same step and timing run in this order.</summary>
    public IReadOnlyList<StepHook> Hooks { get; init; } = [];
}

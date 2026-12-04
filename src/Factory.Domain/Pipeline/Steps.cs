namespace Factory.Domain.Pipeline;

/// <summary>Built-in steps in route order, plus <see cref="Custom"/> for a project's own steps (ADR-0014).</summary>
public enum StepKind
{
    Refinement,
    Planning,

    /// <summary>A human gate, not an agent step: manual tasks wait here for the plan to be approved.</summary>
    PlanApproval,
    Implement,
    WriteTests,
    Critic,
    Judge,
    Acceptance,

    /// <summary>
    /// The agent's security review of an accepted change, after the scanners of acceptance (ADR-0011, T-017): mandatory,
    /// a failure goes to a fix like failed acceptance.
    /// </summary>
    SecurityReview,

    /// <summary>The commit message and pull request text, written by an agent before Publish PR; on only with it (ADR-0014).</summary>
    ReleaseNotes,
    Publish,
    Custom,
}

/// <summary>Pipeline stage, the zones of the "How the factory works" diagram.</summary>
public enum Stage
{
    Preparation,
    Production,
    Acceptance,
    Release,
}

/// <summary>A step in a task's route: a built-in kind, or a custom step by its id from the profile.</summary>
public sealed record StepRef
{
    private StepRef(StepKind kind, string? customId)
    {
        Kind = kind;
        CustomId = customId;
    }

    public StepKind Kind { get; }

    /// <summary>The custom step's id; null for built-in steps.</summary>
    public string? CustomId { get; }

    public bool IsCustom => Kind == StepKind.Custom;

    public static StepRef Builtin(StepKind kind) =>
        kind == StepKind.Custom
            ? throw new ArgumentException("Use StepRef.Custom(id) for custom steps.", nameof(kind))
            : new StepRef(kind, null);

    public static StepRef Custom(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return new StepRef(StepKind.Custom, id);
    }

    public static readonly StepRef Refinement = new(StepKind.Refinement, null);
    public static readonly StepRef Planning = new(StepKind.Planning, null);
    public static readonly StepRef PlanApproval = new(StepKind.PlanApproval, null);
    public static readonly StepRef Implement = new(StepKind.Implement, null);
    public static readonly StepRef WriteTests = new(StepKind.WriteTests, null);
    public static readonly StepRef Critic = new(StepKind.Critic, null);
    public static readonly StepRef Judge = new(StepKind.Judge, null);
    public static readonly StepRef Acceptance = new(StepKind.Acceptance, null);
    public static readonly StepRef SecurityReview = new(StepKind.SecurityReview, null);
    public static readonly StepRef ReleaseNotes = new(StepKind.ReleaseNotes, null);
    public static readonly StepRef Publish = new(StepKind.Publish, null);

    public override string ToString() => IsCustom ? $"custom:{CustomId}" : Kind.ToString();

    /// <summary>The stored form: <c>write_tests</c>, <c>custom:lint</c> (tasks.next_step).</summary>
    public string ToKey() => IsCustom ? $"custom:{CustomId}" : Profiles.BuiltinStep.Name(Kind);

    public static StepRef FromKey(string key) =>
        key.StartsWith("custom:", StringComparison.Ordinal)
            ? Custom(key["custom:".Length..])
            : Builtin(Profiles.BuiltinStep.Parse(key));
}

public static class Stages
{
    /// <summary>The stage of a built-in step.</summary>
    public static Stage Of(StepKind kind) => kind switch
    {
        StepKind.Refinement or StepKind.Planning or StepKind.PlanApproval => Stage.Preparation,
        StepKind.Implement or StepKind.WriteTests or StepKind.Critic or StepKind.Judge => Stage.Production,
        StepKind.Acceptance or StepKind.SecurityReview => Stage.Acceptance,
        StepKind.ReleaseNotes or StepKind.Publish => Stage.Release,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Custom steps carry their own stage."),
    };
}

/// <summary>What a step reported. Each step accepts only its own verdicts.</summary>
public enum StepVerdict
{
    /// <summary>Planning, Implement, Write tests, Release notes, Publish finished.</summary>
    Done,

    /// <summary>Refinement: nothing to ask.</summary>
    NoQuestions,

    /// <summary>Refinement: questions for a human.</summary>
    Questions,

    /// <summary>Refinement: the task cannot be done as asked (contradictory, against the project's rules, forbidden paths).</summary>
    Blocked,

    /// <summary>Implement during a fix: a human must decide; another fix would not help.</summary>
    NeedsHuman,

    /// <summary>Critic.</summary>
    Accept,

    /// <summary>Critic.</summary>
    Reject,

    /// <summary>Judge picked a round.</summary>
    Decided,

    /// <summary>Judge could not pick a round.</summary>
    Undecided,

    /// <summary>Acceptance, Security review and custom steps.</summary>
    Pass,

    /// <summary>Acceptance, Security review and custom steps.</summary>
    Fail,
}

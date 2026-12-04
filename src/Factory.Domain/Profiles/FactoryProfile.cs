using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Factory.Domain.Pipeline;
using Factory.Domain.Risk;

namespace Factory.Domain.Profiles;

/// <summary>
/// A project profile with the factory defaults filled in (ADR-0009). Built only from a document that passed the
/// schema, so enum fields hold known values; the fields cross-checked by <see cref="ProfileRules"/> (step names in
/// <c>after</c>, <c>hooks</c>, <c>skills</c>) stay strings until then.
/// </summary>
public sealed record FactoryProfile
{
    public required int Version { get; init; }
    public ProjectInfo? Project { get; init; }
    public ScmInfo? Scm { get; init; }
    public required TasksSettings Tasks { get; init; }
    public EnvironmentSettings? Environment { get; init; }
    public required StepsSettings Steps { get; init; }
    public required AcceptanceSettings Acceptance { get; init; }
    public required ReleaseSettings Release { get; init; }
    public required IReadOnlyList<CustomStepSettings> CustomSteps { get; init; }
    public required IReadOnlyList<SkillBinding> Skills { get; init; }
    public required IReadOnlyList<HookSettings> Hooks { get; init; }
    public required MemorySettings Memory { get; init; }

    internal static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal static FactoryProfile FromDocument(JsonObject document) =>
        document.Deserialize<FactoryProfile>(JsonOptions)
        ?? throw new InvalidOperationException("Profile document is empty.");

    /// <summary>The parts of the profile that shape the task route (T-004). Call on a profile without errors.</summary>
    public PipelineOptions ToPipelineOptions() => new()
    {
        WriteTests = Steps.WriteTests.Enabled,
        Critic = Steps.Critic.Enabled,
        Judge = Steps.Judge.Enabled,
        SkipJudgeOnLowRisk = Steps.Judge.SkipOnLowRisk,
        Publish = Steps.Publish.Enabled,
        MaxRounds = Steps.Critic.MaxRounds,
        MaxFixes = Acceptance.MaxFixes,
        ReplanBeforeStop = Steps.Planning.ReplanBeforeStop,
        CustomSteps = [.. CustomSteps.Select(c => new CustomStepDefinition(
            c.Name,
            c.Name,
            c.Kind,
            c.Stage ?? Stages.Of(BuiltinStep.Parse(c.After)),
            BuiltinStep.Parse(c.After),
            c.Enabled))],
        Hooks = [.. Hooks.Select(h => new StepHook(ToStepRef(h.Step), h.When, h.Run))],
    };

    private static StepRef ToStepRef(string step) =>
        BuiltinStep.TryParse(step, out var kind) ? StepRef.Builtin(kind) : StepRef.Custom(step);
}

public sealed record ProjectInfo
{
    public string? Name { get; init; }
    public string? DefaultBranch { get; init; }
}

public sealed record ScmInfo
{
    public Scm? Provider { get; init; }
    public string? Repo { get; init; }
}

public enum TaskSourceKind
{
    Manual,
    Jira,

    [JsonStringEnumMemberName("github")]
    GitHub,
}

public sealed record TasksSettings
{
    public IReadOnlyList<TaskSourceKind> Sources { get; init; } = [];

    /// <summary>The labels of Jira issues and GitHub Issues alike; see <see cref="IssueLabelNames"/>.</summary>
    public IssueLabels? Labels { get; init; }
    public JiraIntake? Jira { get; init; }
    public int MaxParallel { get; init; }
}

/// <summary>
/// The labels of the issue trackers (T-012, T-013), the same for Jira and GitHub Issues: the trigger label hands an issue
/// to the factory, which takes it off and shows how the task goes with one result label at a time. The factory writes
/// nothing else into an issue: questions, plans and STOPs go to its Inbox and to mail. Every name has a default, see
/// <see cref="IssueLabelNames"/>.
/// </summary>
public sealed record IssueLabels
{
    public string? Trigger { get; init; }
    public string? Question { get; init; }
    public string? Blocked { get; init; }
    public string? Failed { get; init; }
    public string? Done { get; init; }
}

/// <summary>The label names of the issue trackers with the defaults filled in.</summary>
public sealed record IssueLabelNames(string Trigger, string Question, string Blocked, string Failed, string Done)
{
    public static IssueLabelNames Of(IssueLabels? labels) => new(
        Name(labels?.Trigger, "agent"),
        Name(labels?.Question, "agent-question"),
        Name(labels?.Blocked, "agent-blocked"),
        Name(labels?.Failed, "agent-failed"),
        Name(labels?.Done, "agent-done"));

    /// <summary>The labels that tell how a task went: one of them at a time is on the issue.</summary>
    public IReadOnlyList<string> ResultLabels => [Question, Blocked, Failed, Done];

    /// <summary>All five with the profile path of each, the trigger first.</summary>
    public IReadOnlyList<(string Path, string Name)> All =>
    [
        ("tasks.labels.trigger", Trigger),
        ("tasks.labels.question", Question),
        ("tasks.labels.blocked", Blocked),
        ("tasks.labels.failed", Failed),
        ("tasks.labels.done", Done),
    ];

    /// <summary>
    /// A name both trackers take as one label: Jira splits labels at spaces, and a comma separates labels in GitHub's
    /// issue filter; <c>.</c> and <c>..</c> would turn into other paths of GitHub's label URLs.
    /// </summary>
    public static bool IsValid(string name) =>
        name.Length is > 0 and <= 50 && name is not ("." or "..") && !name.Any(c => char.IsWhiteSpace(c) || c == ',' || char.IsControl(c));

    internal static string Name(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}

/// <summary>Tasks from Jira issues (T-013): the Jira project, and where a done task's issue moves.</summary>
public sealed record JiraIntake
{
    public string? ProjectKey { get; init; }

    /// <summary>The status a done task's issue moves to, by the transition that leads there; default Under Review.</summary>
    public string? ReviewStatus { get; init; }

    public static string ReviewStatusOf(JiraIntake? intake) => IssueLabelNames.Name(intake?.ReviewStatus, "Under Review");
}

public sealed record EnvironmentSettings
{
    public string? Restore { get; init; }
    public string? Build { get; init; }
    public ServicesSettings? Services { get; init; }
}

public sealed record ServicesSettings
{
    public string? File { get; init; }
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
}

public enum Effort
{
    Low,
    Medium,
    High,
    Xhigh,
}

/// <summary>A built-in step: a switch plus the model it runs on. Fundamental steps ignore nothing but reject <c>enabled: false</c>.</summary>
public record StepSettings
{
    public bool Enabled { get; init; } = true;
    public string? Model { get; init; }
    public Effort? Effort { get; init; }
    public string? Timeout { get; init; }

    [JsonIgnore]
    public TimeSpan? TimeoutSpan => Timeout is null ? null : Durations.Parse(Timeout);
}

/// <summary>
/// Planning (ADR-0005, T-034): the step's own model writes the first plan, <see cref="SecondPlan"/> writes another
/// one independently and at the same time, and <see cref="Synthesis"/> merges them into the plan that goes on.
/// Without a second plan the first one is the plan.
/// </summary>
public sealed record PlanningSettings : StepSettings
{
    public SecondPlanSettings? SecondPlan { get; init; }
    public ModelSettings? Synthesis { get; init; }

    /// <summary>
    /// Before a STOP over rejected rounds, an undecided judge or exhausted fixes, the task goes back to Planning once
    /// with the earlier plan, rounds and remarks (T-038). Off by default until evals measure it.
    /// </summary>
    public bool ReplanBeforeStop { get; init; }

    /// <summary>Two plans and a synthesis: the second plan is on and has a model.</summary>
    [JsonIgnore]
    public bool HasSecondPlan => SecondPlan is { Enabled: true, Model: not null };
}

/// <summary>A model and its effort, for a part of a step.</summary>
public record ModelSettings
{
    public string? Model { get; init; }
    public Effort? Effort { get; init; }
}

public sealed record SecondPlanSettings : ModelSettings
{
    public bool Enabled { get; init; } = true;
}

public sealed record PlanApprovalSettings
{
    public bool Enabled { get; init; } = true;
    public bool ManualTasksOnly { get; init; } = true;
}

public sealed record CriticSettings : StepSettings
{
    public int MaxRounds { get; init; }

    /// <summary>
    /// The second reviewer of a high-risk change (T-041): it reviews the same round independently on another model,
    /// and a blocking remark of either rejects the round. Other changes get one reviewer.
    /// </summary>
    public SecondReviewerSettings? SecondReviewer { get; init; }

    /// <summary>A second reviewer is on and has a model.</summary>
    [JsonIgnore]
    public bool HasSecondReviewer => SecondReviewer is { Enabled: true, Model: not null };
}

public sealed record SecondReviewerSettings : ModelSettings
{
    public bool Enabled { get; init; } = true;
}

/// <summary>The judge (ADR-0008); a low-risk change can go without it (T-041), off by default.</summary>
public sealed record JudgeSettings : StepSettings
{
    /// <summary>A low-risk change whose last critic round was rejected stops for a human at once, as with the judge off.</summary>
    public bool SkipOnLowRisk { get; init; }
}

public sealed record SwitchSettings
{
    public bool Enabled { get; init; } = true;
}

public sealed record StepsSettings
{
    public required StepSettings Refinement { get; init; }
    public required PlanningSettings Planning { get; init; }
    public PlanApprovalSettings PlanApproval { get; init; } = new();
    public required StepSettings Implement { get; init; }
    public required StepSettings WriteTests { get; init; }
    public required CriticSettings Critic { get; init; }
    public required JudgeSettings Judge { get; init; }
    public SwitchSettings Acceptance { get; init; } = new();

    /// <summary>Model of the commit and pull request text; runs whenever Publish PR does, it has no switch of its own.</summary>
    public required StepSettings ReleaseNotes { get; init; }
    public SwitchSettings Publish { get; init; } = new();
}

public record GateSettings
{
    public bool Enabled { get; init; } = true;
    public string? Command { get; init; }
}

public sealed record IntegrationGateSettings : GateSettings
{
    public string? FixFilter { get; init; }
}

public sealed record MutationGateSettings : GateSettings
{
    public int MinScore { get; init; }
}

public sealed record CoverageGateSettings : GateSettings
{
    public int MinNewLines { get; init; }
}

public sealed record TestGates
{
    public required GateSettings Build { get; init; }
    public required GateSettings Unit { get; init; }
    public required IntegrationGateSettings Integration { get; init; }
    public required GateSettings Property { get; init; }
    public required MutationGateSettings Mutation { get; init; }
    public required CoverageGateSettings Coverage { get; init; }
    public required GateSettings Lint { get; init; }
}

public enum Severity
{
    Low,
    Medium,
    High,
    Critical,
}

public sealed record SecurityReviewSettings
{
    public bool Enabled { get; init; } = true;
    public string? Model { get; init; }
    public Effort? Effort { get; init; }
    public IReadOnlyList<Severity> BlockOn { get; init; } = [];
}

public sealed record PoliciesSettings
{
    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string> ForbiddenPaths { get; init; } = [];
    public IReadOnlyList<string> AllowedLicenses { get; init; } = [];

    /// <summary>
    /// The project's risk rules (T-041): a glob to the level a change under it gets at least. They add to the factory's
    /// rules and only raise a level; they apply whether the policies gate is on or not.
    /// </summary>
    public IReadOnlyDictionary<string, RiskLevel> Risk { get; init; } = new Dictionary<string, RiskLevel>();
}

public sealed record SecurityGates
{
    public required GateSettings Sast { get; init; }
    public required GateSettings Sca { get; init; }
    public required GateSettings Secrets { get; init; }
    public required SecurityReviewSettings SecurityReview { get; init; }
    public required PoliciesSettings Policies { get; init; }
}

public sealed record AcceptanceSettings
{
    public int MaxFixes { get; init; }
    public required TestGates Tests { get; init; }
    public required SecurityGates Security { get; init; }

    /// <summary>The proof of a bug fix (T-043): a new or changed test fails on the base commit.</summary>
    public BugfixProofSettings BugfixProof { get; init; } = new();

    /// <summary>The thresholds of a change's size tiers (T-041).</summary>
    public ChangeSizeSettings ChangeSize { get; init; } = new();
}

/// <summary>
/// The size tiers of a change (T-041): trivial up to <see cref="TrivialLines"/> changed lines, lite up to
/// <see cref="LiteLines"/> lines and <see cref="LiteFiles"/> files, full above. A full change is at least medium risk.
/// </summary>
public sealed record ChangeSizeSettings
{
    public int TrivialLines { get; init; } = 10;
    public int LiteLines { get; init; } = 100;
    public int LiteFiles { get; init; } = 20;
}

/// <summary>
/// Whether a bug fix whose new and changed tests all pass on the base commit fails acceptance. Off by default: the
/// result is only reported until the bug-fix classification is measured on evals (T-043).
/// </summary>
public sealed record BugfixProofSettings
{
    public bool Blocking { get; init; }
}

public enum MergePolicy
{
    PrOnly,
    AutoMerge,
}

public sealed record ReleaseSettings
{
    public MergePolicy Merge { get; init; }
    public IReadOnlyList<string> Reviewers { get; init; } = [];

    /// <summary>The branch of a ticket task (T-047): a template with <c>{key}</c>, the Jira key or the issue number.</summary>
    public string Branch { get; init; } = TaskBranches.DefaultTemplate;
}

public sealed record CustomStepSettings
{
    public required string Name { get; init; }

    /// <summary>Filled from <see cref="After"/> when the file leaves it out.</summary>
    public Stage? Stage { get; init; }
    public required string After { get; init; }
    public required CustomStepKind Kind { get; init; }
    public bool Enabled { get; init; } = true;
    public string? Description { get; init; }
    public string? Model { get; init; }
    public Effort? Effort { get; init; }
    public string? Prompt { get; init; }
    public string? Run { get; init; }
    public string? Timeout { get; init; }
}

public sealed record SkillBinding
{
    public required string Path { get; init; }
    public required IReadOnlyList<string> Steps { get; init; }
}

public sealed record HookSettings
{
    public required string Step { get; init; }
    public required HookTiming When { get; init; }
    public required string Run { get; init; }
}

public enum MemoryLint
{
    Daily,
    Weekly,
    Manual,
}

public sealed record MemorySettings
{
    public int BudgetTokens { get; init; }
    public MemoryLint Lint { get; init; }
}

/// <summary>Built-in step names as they appear in <c>factory.yaml</c> (<c>write_tests</c>, <c>plan_approval</c>).</summary>
public static class BuiltinStep
{
    private static readonly Dictionary<string, StepKind> ByName = Enum.GetValues<StepKind>()
        .Where(k => k != StepKind.Custom)
        .ToDictionary(Name, k => k, StringComparer.Ordinal);

    public static IReadOnlyCollection<string> Names => ByName.Keys;

    public static string Name(StepKind kind) => JsonNamingPolicy.SnakeCaseLower.ConvertName(kind.ToString());

    public static bool TryParse(string name, out StepKind kind) => ByName.TryGetValue(name, out kind);

    public static StepKind Parse(string name) =>
        TryParse(name, out var kind) ? kind : throw new ArgumentException($"'{name}' is not a built-in step.", nameof(name));
}

internal static partial class Durations
{
    public static readonly TimeSpan Max = TimeSpan.FromHours(24);

    public static TimeSpan Parse(string value) =>
        TryParse(value, out var duration) ? duration : throw new FormatException($"'{value}' is not a duration like 45m, up to 24h.");

    public static bool TryParse(string value, out TimeSpan duration)
    {
        duration = default;
        if (!Pattern().IsMatch(value))
        {
            return false;
        }

        var amount = int.Parse(value.AsSpan(0, value.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture);
        duration = value[^1] switch
        {
            's' => TimeSpan.FromSeconds(amount),
            'm' => TimeSpan.FromMinutes(amount),
            _ => TimeSpan.FromHours(amount),
        };
        return duration <= Max;
    }

    // \z, not $: the schema's ECMA pattern lets "45m\n" through.
    [System.Text.RegularExpressions.GeneratedRegex(@"\A[1-9][0-9]{0,4}[smh]\z")]
    private static partial System.Text.RegularExpressions.Regex Pattern();
}

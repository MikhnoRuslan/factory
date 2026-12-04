using Factory.Data;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Domain.Readiness;
using Factory.Workspace;

namespace Factory.AgentRunner.Agents;

/// <summary>
/// What the agent steps need (T-035): the CLIs the profile's models run on are installed and logged in with the
/// factory's own profile, and Claude's subscription limits can be read. Nothing is sent to a model: a version and a
/// login status cost no tokens.
/// </summary>
public sealed class AgentReadiness(AgentOptions options, SubscriptionLimits limits) : IReadinessCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public int Order => 20;

    public ReadinessGroup FirstGroup => ReadinessGroup.Agents;

    public async Task<IReadOnlyList<ReadinessItem>> CheckAsync(ReadinessContext context, CancellationToken cancellationToken = default)
    {
        var executors = Executors(context.Profile);
        var items = new List<ReadinessItem>();

        if (!executors.Contains(Executor.Claude))
        {
            items.Add(new ReadinessItem(ReadinessGroup.Agents, "agent.claude", ReadinessStatus.Off, "off"));
        }
        else
        {
            var version = await RunAsync(options.ClaudeCommand, ["--version"], context.Checkout, ClaudeCodeBackend.Environment(options), cancellationToken);
            items.Add(Installed("agent.claude", options.ClaudeCommand, version));

            // The CLI keeps its login in the factory's own profile (ADR-0004); without it every step fails at once.
            var credentials = Path.Combine(options.ClaudeConfigDir, ".credentials.json");
            items.Add(File.Exists(credentials)
                ? new ReadinessItem(ReadinessGroup.Agents, "agent.claude.login", ReadinessStatus.Ok, "logged_in")
                : new ReadinessItem(ReadinessGroup.Agents, "agent.claude.login", ReadinessStatus.Failed, "not_logged_in",
                    new Dictionary<string, string> { ["dir"] = options.ClaudeConfigDir }));

            var snapshot = await limits.GetAsync(cancellationToken);
            items.Add(snapshot.Claude.Windows.Count > 0
                ? new ReadinessItem(ReadinessGroup.Agents, "agent.claude.limits", ReadinessStatus.Ok, "limits_read",
                    new Dictionary<string, string> { ["budget"] = DbValues.LimitStatus.ToDb(snapshot.Claude.Budget.Status) })
                : new ReadinessItem(ReadinessGroup.Agents, "agent.claude.limits", ReadinessStatus.Warning, "limits_unread"));
        }

        if (!executors.Contains(Executor.Codex))
        {
            items.Add(new ReadinessItem(ReadinessGroup.Agents, "agent.codex", ReadinessStatus.Off, "off"));
        }
        else
        {
            var version = await RunAsync(options.CodexCommand, ["--version"], context.Checkout, CodexBackend.Environment(options), cancellationToken);
            items.Add(Installed("agent.codex", options.CodexCommand, version));
            if (version.ExitCode == 0)
            {
                var login = await RunAsync(options.CodexCommand, ["login", "status"], context.Checkout, CodexBackend.Environment(options), cancellationToken);
                items.Add(login.ExitCode == 0
                    ? new ReadinessItem(ReadinessGroup.Agents, "agent.codex.login", ReadinessStatus.Ok, "logged_in")
                    : new ReadinessItem(ReadinessGroup.Agents, "agent.codex.login", ReadinessStatus.Failed, "not_logged_in",
                        new Dictionary<string, string> { ["dir"] = options.CodexHome }, login.Output));
            }
        }

        return items;
    }

    /// <summary>The CLIs the enabled agent steps run on, by their models (ADR-0004).</summary>
    public static IReadOnlySet<Executor> Executors(FactoryProfile profile)
    {
        var steps = profile.Steps;
        var models = new List<string?>();
        void Add(StepSettings step)
        {
            if (step.Enabled)
            {
                models.Add(step.Model);
            }
        }

        Add(steps.Refinement);
        Add(steps.Planning);
        if (steps.Planning.Enabled && steps.Planning.SecondPlan is { Enabled: true } second)
        {
            models.Add(second.Model);
        }

        if (steps.Planning.Enabled && steps.Planning.Synthesis is { } synthesis)
        {
            models.Add(synthesis.Model);
        }

        Add(steps.Implement);
        Add(steps.WriteTests);
        Add(steps.Critic);
        if (steps.Critic.Enabled && steps.Critic.SecondReviewer is { Enabled: true } reviewer)
        {
            models.Add(reviewer.Model);
        }

        Add(steps.Judge);
        Add(steps.ReleaseNotes);
        if (profile.Acceptance.Security.SecurityReview.Enabled)
        {
            models.Add(profile.Acceptance.Security.SecurityReview.Model);
        }

        models.AddRange(profile.CustomSteps.Where(c => c.Enabled && c.Kind == CustomStepKind.Agent).Select(c => c.Model));
        return models.Select(StepCatalog.ForModel).ToHashSet();
    }

    private static ReadinessItem Installed(string key, string command, (int? ExitCode, string Output) run) => run.ExitCode == 0
        ? new ReadinessItem(ReadinessGroup.Agents, key, ReadinessStatus.Ok, "installed", new Dictionary<string, string> { ["version"] = run.Output.Trim() })
        : new ReadinessItem(ReadinessGroup.Agents, key, ReadinessStatus.Failed, "not_installed", new Dictionary<string, string> { ["command"] = command }, run.Output);

    private static async Task<(int? ExitCode, string Output)> RunAsync(
        string command, IReadOnlyList<string> arguments, string folder, IReadOnlyDictionary<string, string?> environment, CancellationToken cancellationToken)
    {
        var output = new List<string>();
        var outcome = await ProcessRunner.RunAsync(new ProcessSpec(command, arguments, folder, null, Timeout, environment), output.Add, cancellationToken);
        var text = string.Join('\n', output.TakeLast(20));
        if (outcome.Stderr.Length > 0)
        {
            text += (text.Length > 0 ? "\n" : "") + outcome.Stderr.Trim();
        }

        return (outcome.NotStarted || outcome.TimedOut ? null : outcome.ExitCode, text);
    }
}

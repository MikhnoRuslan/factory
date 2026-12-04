using Factory.AgentRunner;
using Factory.AgentRunner.Memory;
using Factory.Api.Api;
using Factory.Api.Startup;
using Factory.Data;
using Factory.Notifications;
using Factory.Orchestrator;
using Factory.Scm;
using Factory.Scm.Intake;
using Factory.Scm.Intake.Jira;
using Factory.Scm.Publishing;
using Factory.Verification;
using Factory.Verification.Acceptance;
using Factory.Verification.Evals;
using Factory.Verification.Readiness;
using Factory.Workspace;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;

// `dotnet run --project src/Factory.Api -- --check` reports the environment and exits (./factory.ps1 check).
var checkOnly = args.Contains("--check");

var builder = WebApplication.CreateBuilder(args);

// `--login claude|codex` (./factory.ps1 login) signs the factory's agent profiles in and exits; no database needed.
var login = Array.IndexOf(args, "--login");
if (login >= 0)
{
    var factory = builder.Configuration.GetSection(FactoryOptions.Section).Get<FactoryOptions>() ?? new FactoryOptions();
    return await AgentLogin.RunAsync(factory, login + 1 < args.Length ? args[login + 1] : "claude");
}

builder.Services.AddOptions<FactoryOptions>().BindConfiguration(FactoryOptions.Section);
builder.Services.AddSingleton<IValidateOptions<FactoryOptions>, FactoryOptionsValidator>();
builder.Services.AddSingleton<IToolProbe, ProcessToolProbe>();
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(FactoryStartup.ResolveConnectionString(builder.Configuration)));

// Project variables (T-045) are encrypted with Factory:Variables:Key, or a key file the factory keeps next to its data.
builder.Services.AddSingleton(provider => VariableCipher.Create(
    builder.Configuration.GetValue<string?>("Factory:Variables:Key"),
    Path.Combine(provider.GetRequiredService<IOptions<FactoryOptions>>().Value.DataDirectory, "variables.key")));
builder.Services.AddSingleton<ProjectVariableRepository>();

builder.Services.AddFactoryOrchestrator();
builder.Services.AddFactoryScm();
builder.Services.AddFactoryVerification(provider =>
{
    var factory = provider.GetRequiredService<IOptions<FactoryOptions>>().Value;
    return new VerificationOptions
    {
        Instance = VerificationOptions.InstanceOf(factory.DataDirectory),
        DataDirectory = factory.DataDirectory,
        ContainerCommand = factory.ContainerEngine.Command,
    };
});
builder.Services.AddFactoryWorkspaces(provider =>
{
    var factory = provider.GetRequiredService<IOptions<FactoryOptions>>().Value;
    return new Factory.Workspace.WorkspaceOptions { Root = Path.Combine(factory.DataDirectory, "workspaces"), GitCommand = factory.Git.Command };
});
builder.Services.AddFactoryAgentRunner(
    provider =>
    {
        var factory = provider.GetRequiredService<IOptions<FactoryOptions>>().Value;
        return new Factory.AgentRunner.Agents.AgentOptions
        {
            // Resolved here: on Windows the Codex CLI is a .cmd shim that a bare name does not start.
            ClaudeCommand = ExecutableResolver.Resolve(factory.Claude.Command) ?? factory.Claude.Command,
            ClaudeConfigDir = factory.ResolveClaudeConfigDir(),
            CodexCommand = ExecutableResolver.Resolve(factory.Codex.Command) ?? factory.Codex.Command,
            CodexHome = factory.ResolveCodexHome(),
        };
    },
    provider => new AgentRunnerOptions
    {
        DataDirectory = provider.GetRequiredService<IOptions<FactoryOptions>>().Value.DataDirectory,
        Lease = provider.GetRequiredService<IOptions<OrchestratorOptions>>().Value.Lease,
        IdleTimeout = builder.Configuration.GetValue("Factory:AgentRunner:IdleTimeout", TimeSpan.FromMinutes(10)),
    },
    new AgentWorkerOptions { Enabled = builder.Configuration.GetValue("Factory:AgentRunner:Enabled", true) });
builder.Services.AddFactoryMemory(new MemoryOptions { Enabled = builder.Configuration.GetValue("Factory:Memory:Enabled", true) });

builder.Services.AddFactoryPublishing(
    provider => new PublishOptions
    {
        Lease = provider.GetRequiredService<IOptions<OrchestratorOptions>>().Value.Lease,
        FactoryUrl = builder.Configuration.GetValue<string?>("Factory:Url"),
    },
    new PublishWorkerOptions { Enabled = builder.Configuration.GetValue("Factory:Publish:Enabled", true) });
builder.Services.AddFactoryAcceptance(
    provider => new AcceptanceRunnerOptions { Lease = provider.GetRequiredService<IOptions<OrchestratorOptions>>().Value.Lease },
    new AcceptanceWorkerOptions { Enabled = builder.Configuration.GetValue("Factory:Acceptance:Enabled", true) });

// Eval runs (T-027): the dataset is the repository's evals/ folder, set by ./factory.ps1 or Factory:Evals:Root.
builder.Services.AddFactoryEvals(
    provider =>
    {
        var factory = provider.GetRequiredService<IOptions<FactoryOptions>>().Value;
        return new EvalOptions
        {
            Root = builder.Configuration.GetValue<string?>("Factory:Evals:Root"),
            Version = builder.Configuration.GetValue("Factory:Evals:Version", "v1")!,
            WorkDirectory = Path.Combine(factory.DataDirectory, "evals"),
            GitCommand = factory.Git.Command,
        };
    },
    new EvalWorkerOptions { Enabled = builder.Configuration.GetValue("Factory:Evals:Enabled", true) });

// Readiness check of a project (T-035): the SCM, agent runner and gates add their parts.
builder.Services.AddFactoryReadiness(new ReadinessWorkerOptions { Enabled = builder.Configuration.GetValue("Factory:Readiness:Enabled", true) });

// Polls only projects whose profile lists github in tasks.sources; webhooks cannot reach a local factory (ADR-0012).
builder.Services.AddFactoryGitHubIntake(new GitHubIntakeOptions
{
    Enabled = builder.Configuration.GetValue("Factory:Intake:GitHub:Enabled", true),
    Interval = builder.Configuration.GetValue("Factory:Intake:GitHub:Interval", TimeSpan.FromMinutes(1)),
});

// Jira issues by polling too (T-013); the site and credentials are Factory:Jira:Site, :Email and :Token.
builder.Services.AddFactoryJiraIntake(new JiraIntakeOptions
{
    Enabled = builder.Configuration.GetValue("Factory:Intake:Jira:Enabled", true),
    Interval = builder.Configuration.GetValue("Factory:Intake:Jira:Interval", TimeSpan.FromMinutes(1)),
});

// Mail when a task waits for a human (T-014): off until Factory:Notifications:Graph is set; the sign-in's tenant serves
// when it names none, and the mails link to Factory:Url (or the address the factory listens on).
builder.Services.AddFactoryNotifications(options =>
{
    if (string.IsNullOrWhiteSpace(options.Graph.TenantId))
    {
        options.Graph.TenantId = builder.Configuration.GetValue<string?>("Factory:Auth:TenantId");
    }

    options.FactoryUrl ??= builder.Configuration.GetValue<string?>("Factory:Url") ?? NotificationOptions.ListeningUrl(builder.Configuration["urls"]);
});

builder.Services.AddHealthChecks().AddCheck<FactoryDbHealthCheck>("factory-db", tags: ["ready"]);
builder.Services.AddFactoryApi(liveEvents: builder.Configuration.GetValue("Factory:Api:LiveEvents", true));
builder.Services.AddFactoryAccess(builder.Configuration);

var app = builder.Build();

// Server mode signs people in before anything but the health checks answers (ADR-0017, T-025).
app.UseFactoryAccess();

// Liveness answers without dependencies; readiness includes Factory DB. Both stay open for a load balancer's probes.
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
app.MapFactoryApi();
var factoryOptions = app.Services.GetRequiredService<IOptions<FactoryOptions>>().Value;
app.MapFactoryWeb(factoryOptions.ResolveWebRoot(), signedIn: factoryOptions.Mode == FactoryMode.Server);

var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Factory.Startup");
if (!await FactoryStartup.PrepareAsync(app.Services, app.Configuration, checkOnly, logger, app.Lifetime.ApplicationStopping))
{
    logger.CannotStart();
    return 1;
}

if (checkOnly)
{
    return 0;
}

await app.StartAsync();

// The configuration check above runs before binding; this one sees what Kestrel actually listens on.
if (app.Services.GetRequiredService<IOptions<FactoryOptions>>().Value.Mode == FactoryMode.Local)
{
    var exposed = FactoryStartup.NonLoopbackAddresses(app.Urls).ToList();
    if (exposed.Count > 0)
    {
        exposed.ForEach(logger.NonLoopbackUrl);
        logger.CannotStart();
        await app.StopAsync();
        return 1;
    }
}

await app.WaitForShutdownAsync();
return 0;

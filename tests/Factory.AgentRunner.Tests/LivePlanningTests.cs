using System.Text.Json;
using Factory.AgentRunner.Agents;
using Factory.Data;
using Factory.Data.Migrations;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Testing;
using Factory.Workspace;
using Npgsql;

namespace Factory.AgentRunner.Tests;

/// <summary>
/// Planning with real agents (T-034): Fable and Codex write a plan each, Fable merges them. Costs subscription limits,
/// so it runs only with <c>FACTORY_LIVE_AGENTS=1</c>, after <c>./factory.ps1 login</c>.
/// </summary>
public sealed class LivePlanningTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_plans_and_a_synthesis_make_one_plan()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_LIVE_AGENTS") == "1", "Set FACTORY_LIVE_AGENTS=1 to run real agents.");
        var root = Path.Combine(Path.GetTempPath(), "factory-live-plan-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var origin = await TestRepository.CreateOriginAsync(root, new Dictionary<string, string>
            {
                ["Calc.cs"] = "public static class Calc\n{\n    public static int Add(int a, int b) => a - b;\n}\n",
            });
            await using var db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
            await new MigrationRunner(db).MigrateAsync(Ct);
            var options = new OrchestrationOptions { Lease = TimeSpan.FromSeconds(45) };
            var cache = new ProfileCache();
            var broker = new StepBroker(db, cache, options);
            var engine = new TaskEngine(db, cache, options);
            var tasks = new TaskRepository(db);
            var actions = new HumanActionRepository(db);
            var runs = new AgentRunRepository(db);
            var projects = new ProjectRepository(db);
            var git = new WorkspaceManager(new WorkspaceOptions { Root = Path.Combine(root, "factory") });
            var data = Environment.GetEnvironmentVariable("Factory__DataDirectory")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DarkFactory");
            var agents = new AgentOptions
            {
                ClaudeCommand = OperatingSystem.IsWindows() ? "claude.exe" : "claude",
                ClaudeConfigDir = Path.Combine(data, "claude"),
                CodexHome = Path.Combine(data, "codex"),
            };
            var runner = new AgentStepRunner(
                [new ClaudeCodeBackend(agents), new CodexBackend(agents)], new Steps.StepContracts(tasks, actions, runs, git),
                new StepWorkspaces(git, broker, tasks, projects), broker, tasks, projects, new ProfileRepository(db), runs, git,
                new AgentRunnerOptions { DataDirectory = Path.Combine(root, "data"), Lease = options.Lease });

            // Small effort keeps the run short; the models are the factory's defaults for Planning.
            var profile = ProfileLoader.FromYaml(
                "version: 2\nsteps:\n  planning:\n    effort: low\n    second_plan: { effort: low }\n    synthesis: { effort: low }\n");
            var project = await projects.AddAsync(
                new NewProject("calc", "#5e6ad2", Scm.GitHub, origin, "main"), ProfileSource.Repo, profile.Document!.ToJsonString(), cancellationToken: Ct);
            var (task, _) = await tasks.AddAsync(new NewTask(project.Id, TaskSource.Jira, "REF-1", "Fix Add", "Calc.Add subtracts; it must add."), Ct);
            await engine.AdmitAllAsync(Ct);
            var refinement = (await broker.ClaimAsync("w1", [Executor.Claude, Executor.Codex], Ct))!;
            await broker.CompleteAsync(refinement, "w1", StepVerdict.NoQuestions,
                """{"summary":"Fix Calc.Add","questions":[],"learnings":[],"memory_cited":[]}""", Ct);

            var planning = (await broker.ClaimAsync("w1", [Executor.Claude, Executor.Codex], Ct))!;
            Assert.Equal(StepRef.Planning, planning.Step);
            var result = await runner.RunAsync(planning, "w1", Ct);

            var run = (await actions.ListStepRunsAsync(task.Id, Ct)).Single(r => r.Step == StepRef.Planning);
            Assert.True(result == StepRunResult.Completed, run.Error);
            using var plan = JsonDocument.Parse(run.ResultJson!);
            Assert.Contains("Calc.cs", plan.RootElement.GetProperty("files").GetRawText(), StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(plan.RootElement.GetProperty("rationale").GetString()));
            var drafts = plan.RootElement.GetProperty("drafts").EnumerateArray().ToList();
            Assert.Equal(["fable-5.2", "gpt-6.2-astra"], drafts.Select(d => d.GetProperty("model").GetString()));
            Assert.All(drafts, d => Assert.Equal(JsonValueKind.Object, d.GetProperty("plan").ValueKind));
        }
        finally
        {
            TestRepository.Delete(root);
        }
    }
}

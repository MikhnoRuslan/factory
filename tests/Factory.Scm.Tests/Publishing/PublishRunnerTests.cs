using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Migrations;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Domain.Risk;
using Factory.Scm.Publishing;
using Factory.Testing;
using Factory.Workspace;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Factory.Scm.Tests.Publishing;

/// <summary>
/// Publish PR on Factory DB (T-019): the pull request gets the release notes and the acceptance report, the task ends
/// with its pull request, merged right away only under auto_merge, and the watcher follows it afterwards.
/// </summary>
public sealed class PublishRunnerTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string ReleaseNotesAnswer = """
        {"title":"REF-1: Add order export","changes":{"new":["CSV export of orders"],"update":[],"fix":[],"remove":[],"refactor":[]},
         "notes":[],"revert":[],"learnings":[],"memory_cited":[]}
        """;

    private static readonly Executor[] Agents = [Executor.Claude, Executor.Codex];

    private readonly GitRunner _git = new();
    private readonly FakeProvider _provider = new();
    private string _root = null!;
    private string _origin = null!;
    private NpgsqlDataSource _db = null!;
    private StepBroker _broker = null!;
    private TaskEngine _engine = null!;
    private TaskRepository _tasks = null!;
    private ProjectRepository _projects = null!;
    private HumanActionRepository _actions = null!;
    private AcceptanceReportRepository _reports = null!;
    private StepWorkspaces _steps = null!;
    private WorkspaceManager _workspaces = null!;
    private PublishRunner _runner = null!;
    private PullRequestWatcher _watcher = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "factory-pub-" + Guid.NewGuid().ToString("N")[..8]);
        _origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        Directory.CreateDirectory(_root);
        await _git.RunAsync(_root, ["init", "--bare", "--quiet", "--initial-branch=main", _origin], Ct);
        await _git.RunAsync(_root, ["init", "--quiet", "--initial-branch=main", seed], Ct);
        Directory.CreateDirectory(Path.Combine(seed, ".github"));
        await File.WriteAllTextAsync(Path.Combine(seed, ".github", "PULL_REQUEST_TEMPLATE.md"), "## Checklist\n\n- [ ] Reviewed\n", Ct);
        await _git.RunAsync(seed, ["add", "--all"], Ct);
        await _git.RunAsync(seed, ["-c", "user.name=dev", "-c", "user.email=dev@example.com", "commit", "--quiet", "-m", "init"], Ct);
        await _git.RunAsync(seed, ["push", "--quiet", _origin, "main"], Ct);

        _db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await new MigrationRunner(_db).MigrateAsync(Ct);
        var queue = new OrchestrationOptions { Lease = TimeSpan.FromSeconds(30) };
        var cache = new ProfileCache();
        _broker = new StepBroker(_db, cache, queue);
        _engine = new TaskEngine(_db, cache, queue);
        _tasks = new TaskRepository(_db);
        _projects = new ProjectRepository(_db);
        _actions = new HumanActionRepository(_db);
        _reports = new AcceptanceReportRepository(_db);
        var workspaces = _workspaces = new WorkspaceManager(new WorkspaceOptions { Root = Path.Combine(_root, "factory") });
        _steps = new StepWorkspaces(workspaces, _broker, _tasks, _projects);
        var gateway = new ScmGateway([_provider], workspaces, NullLogger<ScmGateway>.Instance);
        var options = new PublishOptions { Lease = queue.Lease, FactoryUrl = "http://localhost:5180" };
        _runner = new PublishRunner(_steps, _broker, _tasks, _projects, new ProfileRepository(_db), _actions, _reports, gateway, options, NullLogger<PublishRunner>.Instance, workspaces);
        _watcher = new PullRequestWatcher(_tasks, _projects, gateway, options, new PublishWorkerOptions(), NullLogger<PullRequestWatcher>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is not worth failing a test for.
        }
    }

    [Fact]
    public async Task Pull_request_gets_the_release_notes_the_acceptance_report_and_the_checklist_and_ends_the_task()
    {
        var id = await TaskAtPublishAsync("pr_only");

        Assert.Equal(PublishRunResult.Published, await RunPublishAsync());

        var draft = Assert.Single(_provider.Drafts);
        Assert.Equal(("REF-1: Add order export", $"factory/{id}", "main"), (draft.Title, draft.Head, draft.Base));
        Assert.Contains("New:\n- CSV export of orders", draft.Body, StringComparison.Ordinal);
        Assert.Contains("**Acceptance** passed (run 1)", draft.Body, StringComparison.Ordinal);
        Assert.Contains("## Checklist\n\n- [ ] Reviewed", draft.Body, StringComparison.Ordinal);
        Assert.Contains($"http://localhost:5180/tasks/{id}", draft.Body, StringComparison.Ordinal);
        Assert.Empty(_provider.Merges);

        var task = (await _tasks.GetAsync(id, Ct))!;
        Assert.Equal((FactoryTaskStatus.Done, TaskOutcome.PrOpen, "https://github.com/acme/orders-api/pull/1"), (task.Status, task.Outcome, task.PrUrl));
    }

    [Fact]
    public async Task Auto_merge_merges_with_the_release_notes_as_the_commit_and_the_task_ends_merged()
    {
        var id = await TaskAtPublishAsync("auto_merge");

        await RunPublishAsync();

        var (_, commit) = Assert.Single(_provider.Merges);
        Assert.Equal("REF-1: Add order export", commit!.Title);
        Assert.Contains("CSV export of orders", commit.Message, StringComparison.Ordinal);
        Assert.Equal(TaskOutcome.Merged, (await _tasks.GetAsync(id, Ct))!.Outcome);
    }

    [Fact]
    public async Task High_risk_change_waits_for_a_person_under_auto_merge_and_its_pull_request_says_why()
    {
        var id = await TaskAtPublishAsync("auto_merge");
        var risk = new RiskAssessment(RiskLevel.High, ChangeSize.Full, 12, 1,
            [new RiskReason(RiskReasons.Migration, RiskLevel.High, "db/migrations/V3__orders.sql")]);
        await using (var command = _db.CreateCommand("UPDATE tasks SET risk_level = 'high', risk = @risk::jsonb WHERE id = @id"))
        {
            command.Parameters.AddWithValue("risk", risk.ToJson());
            command.Parameters.AddWithValue("id", id);
            await command.ExecuteNonQueryAsync(Ct);
        }

        await RunPublishAsync();

        Assert.Empty(_provider.Merges);
        Assert.Equal(TaskOutcome.PrOpen, (await _tasks.GetAsync(id, Ct))!.Outcome);
        var body = Assert.Single(_provider.Drafts).Body;
        Assert.Contains("## Risk\n\n**High**", body, StringComparison.Ordinal);
        Assert.Contains("A person merges this pull request", body, StringComparison.Ordinal);
        // The stored risk came from work the published branch no longer has (an earlier attempt, T-038): the level
        // stays, the pull request does not name a migration it does not contain.
        Assert.DoesNotContain("`db/migrations/V3__orders.sql`", body, StringComparison.Ordinal);
        Assert.Contains("An earlier, discarded attempt of the task was this risky", body, StringComparison.Ordinal);
        Assert.Contains("## How to revert", body, StringComparison.Ordinal);
        Assert.Contains("## Decisions", body, StringComparison.Ordinal);
        var publish = (await _actions.ListStepRunsAsync(id, Ct)).Single(r => r.Step == StepRef.Publish);
        Assert.Equal("high_risk", (string?)JsonNode.Parse(publish.ResultJson!)!["merge_held"]);
    }

    [Fact]
    public async Task Security_finding_left_to_a_person_holds_the_merge_and_is_named_in_the_pull_request()
    {
        var id = await TaskAtPublishAsync("auto_merge", securityReview: """
            {"findings":[{"severity":"medium","category":"authorization","text":"The rates endpoint is open without sign-in, as the task asks.",
            "file":"src/Rates/RatesEndpoint.cs","line":14,"introduced":false,"needs_decision":true,"fix":"Add sign-in when the project has it."}],
            "summary":"One finding left to a person."}
            """);

        await RunPublishAsync();

        Assert.Empty(_provider.Merges);
        var body = Assert.Single(_provider.Drafts).Body;
        Assert.Contains("## Risk\n\n**High**", body, StringComparison.Ordinal);
        Assert.Contains("- medium, authorization in `src/Rates/RatesEndpoint.cs:14`: The rates endpoint is open without sign-in", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Head_that_is_not_the_accepted_commit_is_not_merged()
    {
        var id = await TaskAtPublishAsync("auto_merge", changeAfterAcceptance: true);

        await RunPublishAsync();

        Assert.Empty(_provider.Merges);
        Assert.Equal(TaskOutcome.PrOpen, (await _tasks.GetAsync(id, Ct))!.Outcome);
        var publish = (await _actions.ListStepRunsAsync(id, Ct)).Single(r => r.Step == StepRef.Publish);
        Assert.Contains("is not the accepted commit", publish.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Merge_of_a_head_nobody_accepted_is_recorded()
    {
        var id = await TaskAtPublishAsync("pr_only");
        await RunPublishAsync();
        _provider.Head = new string('f', 40);
        _provider.State = PullRequestState.Merged;

        Assert.Equal(1, await _watcher.CheckAsync(Ct));

        Assert.Contains(await _tasks.ListEventsAsync(id, Ct), e => e.Kind == "merged_unaccepted_head");
    }

    [Fact]
    public async Task Watcher_turns_a_pull_request_merged_later_into_a_merged_task()
    {
        var id = await TaskAtPublishAsync("pr_only");
        await RunPublishAsync();

        Assert.Equal(0, await _watcher.CheckAsync(Ct));
        _provider.State = PullRequestState.Merged;
        Assert.Equal(1, await _watcher.CheckAsync(Ct));

        Assert.Equal(TaskOutcome.Merged, (await _tasks.GetAsync(id, Ct))!.Outcome);
        Assert.Contains(await _tasks.ListEventsAsync(id, Ct), e => e.Kind == "pr_merged");
        Assert.Equal(0, await _watcher.CheckAsync(Ct));
    }

    [Fact]
    public async Task Queued_auto_merge_is_turned_off_once_when_someone_pushes_to_the_task_branch()
    {
        var id = await TaskAtPublishAsync("auto_merge");
        _provider.MergeOutcome = MergeOutcome.Queued;
        await RunPublishAsync();

        Assert.Equal(0, await _watcher.CheckAsync(Ct));
        _provider.Head = new string('f', 40);
        Assert.Equal(1, await _watcher.CheckAsync(Ct));
        Assert.Equal(0, await _watcher.CheckAsync(Ct));

        Assert.Equal(1, _provider.AutoMergeDisabled);
        Assert.Contains(await _tasks.ListEventsAsync(id, Ct), e => e.Kind == "auto_merge_disabled");
        Assert.Equal(TaskOutcome.PrOpen, (await _tasks.GetAsync(id, Ct))!.Outcome);
    }

    private async Task<PublishRunResult> RunPublishAsync()
    {
        var claim = await _broker.ClaimAsync("publish", [Executor.Tool], [StepKind.Publish], Ct);
        Assert.NotNull(claim);
        return await _runner.RunAsync(claim, "publish", Ct);
    }

    /// <summary>A task through its route up to Publish PR, with release notes and a passed acceptance report.</summary>
    private async Task<long> TaskAtPublishAsync(string merge, bool changeAfterAcceptance = false, string? securityReview = null)
    {
        var profile = ProfileLoader.FromYaml($"version: 1\nrelease:\n  merge: {merge}\n");
        var project = await _projects.AddAsync(
            new NewProject($"p{Guid.NewGuid():N}"[..10], "#5e6ad2", Domain.Scm.GitHub, _origin, "main"), ProfileSource.Repo,
            profile.Document!.ToJsonString(), cancellationToken: Ct);
        var (task, _) = await _tasks.AddAsync(new NewTask(project.Id, TaskSource.Jira, "REF-1", "Add order export", "d"), Ct);
        await _engine.AdmitAllAsync(Ct);
        var workspace = await _steps.EnsureAsync(task.Id, Ct);
        var accepted = await _workspaces.CommitAsync(workspace, "factory: implement", Ct);

        while ((await _actions.ListStepRunsAsync(task.Id, Ct))[^1].Step.Kind != StepKind.Publish)
        {
            var claim = await _broker.ClaimAsync("w", [.. Agents, Executor.Tool], Ct);
            Assert.NotNull(claim);
            if (claim.Step == StepRef.Acceptance)
            {
                await _reports.SaveAsync(task.Id, claim.StepRunId, 0, accepted, true, 90m, 60m,
                    """{"passed":true,"markdown":"### Acceptance passed (run 1)\n\nAll gates passed."}""", Ct);
            }

            if (claim.Step == StepRef.ReleaseNotes && changeAfterAcceptance)
            {
                // A project's own step after acceptance committed something nobody accepted.
                await File.WriteAllTextAsync(Path.Combine(workspace.Path, "late.txt"), "late", Ct);
                await _workspaces.CommitAsync(workspace, "factory: custom step", Ct);
            }

            var result = claim.Step == StepRef.ReleaseNotes ? ReleaseNotesAnswer : claim.Step == StepRef.SecurityReview ? securityReview : null;
            Assert.True(await _broker.CompleteAsync(claim, "w", RouteSimulator.Success(claim.Step), result, Ct));
        }

        return task.Id;
    }

    /// <summary>Serves any URL as acme/orders-api and records the calls; the pull request's state and head are settable.</summary>
    private sealed class FakeProvider : IScmProvider
    {
        public List<PullRequestDraft> Drafts { get; } = [];

        public List<(int Number, MergeCommit? Commit)> Merges { get; } = [];

        public MergeOutcome MergeOutcome { get; set; } = MergeOutcome.Merged;

        public PullRequestState State { get; set; } = PullRequestState.Open;

        public string? Head { get; set; }

        public int AutoMergeDisabled { get; private set; }

        public Domain.Scm Kind => Domain.Scm.GitHub;

        public ScmRepository ParseRepository(string repoUrl) => new("acme", "orders-api");

        public IReadOnlyDictionary<string, string>? GitConfig(string remoteUrl) => null;

        public Task<PullRequest> OpenPullRequestAsync(ScmRepository repository, PullRequestDraft draft, CancellationToken cancellationToken = default)
        {
            Drafts.Add(draft);
            Head = draft.HeadCommit;
            return Task.FromResult(new PullRequest(1, "https://github.com/acme/orders-api/pull/1", PullRequestState.Open, draft.HeadCommit));
        }

        public Task<PullRequest> GetPullRequestAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PullRequest(number, "https://github.com/acme/orders-api/pull/1", State, Head!));

        public Task RequestReviewersAsync(ScmRepository repository, int number, IReadOnlyList<string> reviewers, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<MergeResult> MergeAsync(ScmRepository repository, int number, string headCommit, MergeCommit? commit, CancellationToken cancellationToken = default)
        {
            Merges.Add((number, commit));
            return Task.FromResult(new MergeResult(MergeOutcome, MergeOutcome == MergeOutcome.Queued ? "Required status check is expected." : null));
        }

        public Task DisableAutoMergeAsync(ScmRepository repository, int number, CancellationToken cancellationToken = default)
        {
            AutoMergeDisabled++;
            return Task.CompletedTask;
        }
    }
}

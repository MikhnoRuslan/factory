using Factory.Data;
using Factory.Data.Migrations;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Scm.Intake;
using Factory.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Factory.Scm.Tests.Intake;

/// <summary>
/// The GitHub Issues intake on Factory DB (T-012, clarified 2026-12-04): the same labels as Jira. The trigger label hands
/// an issue over and comes off; one result label at a time shows how the task goes; nothing else is written to the issue.
/// </summary>
public sealed class GitHubIssueIntakeTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Questions = """{"summary":"Export orders","questions":[{"id":"q1","text":"Which API?"},{"id":"q2","text":"CSV or JSON?"}]}""";
    private const string Reference = "acme/orders-api#12";

    private readonly FakeTracker _github = new();
    private NpgsqlDataSource _db = null!;
    private StepBroker _broker = null!;
    private TaskEngine _engine = null!;
    private TaskRepository _tasks = null!;
    private ProjectRepository _projects = null!;
    private HumanActionRepository _actions = null!;
    private GitHubIssueIntake _intake = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await new MigrationRunner(_db).MigrateAsync(Ct);
        var queue = new OrchestrationOptions { Lease = TimeSpan.FromSeconds(30) };
        var cache = new ProfileCache();
        _broker = new StepBroker(_db, cache, queue);
        _engine = new TaskEngine(_db, cache, queue);
        _tasks = new TaskRepository(_db);
        _projects = new ProjectRepository(_db);
        _actions = new HumanActionRepository(_db);
        _intake = new GitHubIssueIntake(_projects, new ProfileRepository(_db), _tasks, _actions, new IssueLabelRepository(_db), _engine, [_github],
            NullLogger<GitHubIssueIntake>.Instance);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Labelled_issue_becomes_one_task_that_reaches_refinement_and_the_label_comes_off()
    {
        var project = await ProjectAsync("[manual, github]");
        _github.Add(12, "agent");

        Assert.Equal(1, (await _intake.PollAsync(Ct)).Created);
        Assert.Empty(_github.Labels(12));
        Assert.Equal("agent", _github.ListedLabel);

        _github.Label(12, "agent"); // a running task: the label only comes off again
        Assert.Equal(0, (await _intake.PollAsync(Ct)).Created);
        Assert.Empty(_github.Labels(12));

        var task = await _tasks.FindByExternalRefAsync(project.Id, TaskSource.GitHub, Reference, Ct);
        Assert.Equal(("Export orders", "As CSV, please.", FactoryTaskStatus.Queued), (task!.Title, task.Description, task.Status));
        await _engine.AdmitAllAsync(Ct);
        var claim = await _broker.ClaimAsync("w", [Executor.Claude, Executor.Codex, Executor.Tool], Ct);
        Assert.Equal((task.Id, StepRef.Refinement), (claim!.TaskId, claim.Step));
    }

    [Fact]
    public async Task Project_without_github_in_its_sources_is_not_polled()
    {
        await ProjectAsync("[manual]");
        _github.Add(12, "agent");

        Assert.Equal(IntakePass.None, await _intake.PollAsync(Ct));
        Assert.Null(_github.ListedLabel);
    }

    [Fact]
    public async Task Questions_get_the_question_label_only_and_an_answer_in_the_inbox_takes_it_off()
    {
        var id = await WaitingTaskAsync();

        var first = await _intake.PollAsync(Ct);
        var second = await _intake.PollAsync(Ct);

        Assert.Equal((1, 0), (first.Labelled, second.Labelled));
        Assert.Equal(["agent-question"], _github.Labels(12));

        var stepRunId = System.Text.Json.Nodes.JsonNode.Parse((await _tasks.GetAsync(id, Ct))!.WaitingJson!)!["step_run_id"]!.GetValue<long>();
        await _actions.AddAsync(id, HumanActionKind.AnswerQuestions, $$"""{"answers":{"q1":"REST","q2":"CSV"},"step_run_id":{{stepRunId}}}""", "dana", Ct);
        await _engine.ApplyHumanActionsAsync(cancellationToken: Ct);

        Assert.Equal(1, (await _intake.PollAsync(Ct)).Labelled);
        Assert.Empty(_github.Labels(12));
    }

    [Fact]
    public async Task Done_task_gets_the_done_label_and_a_stopped_one_failed_until_the_label_back_starts_a_new_attempt()
    {
        var project = await ProjectAsync("[github]");
        _github.Add(12, "agent");
        await _intake.PollAsync(Ct);
        var first = (await _tasks.FindByExternalRefAsync(project.Id, TaskSource.GitHub, Reference, Ct))!;

        await SetAsync(first.Id, "status = 'stopped', outcome = 'stopped', stop_code = 'step_failed', finished_at = now()");
        await _intake.PollAsync(Ct);
        Assert.Equal(["agent-failed"], _github.Labels(12));

        _github.Label(12, "agent");
        Assert.Equal(1, (await _intake.PollAsync(Ct)).Created);
        var second = (await _tasks.FindByExternalRefAsync(project.Id, TaskSource.GitHub, Reference, Ct))!;
        Assert.NotEqual(first.Id, second.Id);
        Assert.Empty(_github.Labels(12));

        await SetAsync(second.Id, "status = 'done', outcome = 'pr_open', pr_url = 'https://github.com/acme/orders-api/pull/3', finished_at = now()");
        await _intake.PollAsync(Ct);
        Assert.Equal(["agent-done"], _github.Labels(12));
    }

    [Fact]
    public async Task Task_that_ended_before_labels_were_kept_does_not_start_again_from_its_old_trigger_label()
    {
        var project = await ProjectAsync("[github]");
        var (old, _) = await _tasks.AddAsync(new NewTask(project.Id, TaskSource.GitHub, Reference, "Export orders", ""), Ct);
        await SetAsync(old.Id, "status = 'stopped', outcome = 'stopped', stop_code = 'step_failed', finished_at = now()");
        _github.Add(12, "agent"); // T-012 left the label on

        Assert.Equal(0, (await _intake.PollAsync(Ct)).Created);
        Assert.Equal(["agent-failed"], _github.Labels(12));
        Assert.Equal(old.Id, (await _tasks.FindByExternalRefAsync(project.Id, TaskSource.GitHub, Reference, Ct))!.Id);
    }

    [Theory]
    [InlineData("acme/orders-api#12", 12)]
    [InlineData("acme/orders-api#0", null)]
    [InlineData("acme/orders-api", null)]
    [InlineData(null, null)]
    public void Issue_number_is_read_from_the_reference(string? reference, int? number) =>
        Assert.Equal(number, GitHubIssueIntake.NumberOf(reference));

    private async Task<Project> ProjectAsync(string sources)
    {
        var profile = ProfileLoader.FromYaml($"version: 4\ntasks:\n  sources: {sources}\n");
        Assert.True(profile.Profile is not null, string.Join("; ", profile.Errors.Select(e => e.Code)));
        return await _projects.AddAsync(
            new NewProject($"p{Guid.NewGuid():N}"[..10], "#5e6ad2", Domain.Scm.GitHub, "https://github.com/acme/orders-api", "main"), ProfileSource.Repo,
            profile.Document!.ToJsonString(), cancellationToken: Ct);
    }

    /// <summary>A task taken from issue #12 whose Refinement asked two questions.</summary>
    private async Task<long> WaitingTaskAsync()
    {
        await ProjectAsync("[github]");
        _github.Add(12, "agent");
        await _intake.PollAsync(Ct);
        await _engine.AdmitAllAsync(Ct);
        var claim = await _broker.ClaimAsync("w", [Executor.Claude, Executor.Codex, Executor.Tool], Ct);
        Assert.True(await _broker.CompleteAsync(claim!, "w", StepVerdict.Questions, Questions, Ct));
        var task = (await _tasks.GetAsync(claim!.TaskId, Ct))!;
        Assert.Equal(WaitingKind.Answers, task.WaitingKind);
        return task.Id;
    }

    /// <summary>Moves a task to a state the test does not walk through step by step.</summary>
    private async Task SetAsync(long taskId, string set)
    {
        await using var command = _db.CreateCommand($"UPDATE tasks SET {set}, updated_at = now() WHERE id = @id");
        command.Parameters.AddWithValue("id", taskId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
    }

    /// <summary>The issues of acme/orders-api and their labels, in memory.</summary>
    private sealed class FakeTracker : IIssueTracker
    {
        private readonly Dictionary<int, List<string>> _labels = [];

        public string? ListedLabel { get; private set; }

        public Domain.Scm Kind => Domain.Scm.GitHub;

        public void Add(int number, params string[] labels) => _labels[number] = [.. labels];

        public void Label(int number, string label) => _labels[number].Add(label);

        public List<string> Labels(int number) => _labels[number];

        public ScmRepository ParseRepository(string repoUrl) => new("acme", "orders-api");

        public Task<IReadOnlyList<Issue>> ListOpenIssuesAsync(ScmRepository repository, string label, CancellationToken cancellationToken = default)
        {
            ListedLabel = label;
            return Task.FromResult<IReadOnlyList<Issue>>(
                [.. _labels.Where(i => i.Value.Contains(label))
                    .Select(i => new Issue(i.Key, "Export orders", "As CSV, please.", "dana", $"https://github.com/acme/orders-api/issues/{i.Key}"))]);
        }

        public Task UpdateLabelsAsync(
            ScmRepository repository, int number, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken cancellationToken = default)
        {
            var labels = _labels[number];
            labels.RemoveAll(l => remove.Contains(l) && !add.Contains(l));
            labels.AddRange(add.Where(l => !labels.Contains(l)));
            return Task.CompletedTask;
        }
    }
}

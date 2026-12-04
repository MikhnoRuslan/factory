using Factory.Data;
using Factory.Data.Migrations;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Scm.Intake;
using Factory.Scm.Intake.Jira;
using Factory.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Factory.Scm.Tests.Intake.Jira;

/// <summary>
/// The Jira intake on Factory DB (T-013, clarified 2026-12-04): the trigger label hands an issue over and comes off; one
/// result label at a time shows how the task goes; the factory writes no comments, answers come from the Inbox.
/// </summary>
public sealed class JiraIssueIntakeTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Questions = """{"summary":"Export orders","questions":[{"id":"q1","text":"Which API?"},{"id":"q2","text":"CSV or JSON?"}]}""";
    private const string Reference = "https://acme.atlassian.net/browse/ORD-7";

    private readonly FakeJira _jira = new();
    private NpgsqlDataSource _db = null!;
    private StepBroker _broker = null!;
    private TaskEngine _engine = null!;
    private TaskRepository _tasks = null!;
    private ProjectRepository _projects = null!;
    private HumanActionRepository _actions = null!;
    private JiraIssueIntake _intake = null!;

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
        _intake = new JiraIssueIntake(_projects, new ProfileRepository(_db), _tasks, _actions, new IssueLabelRepository(_db),
            _engine, _jira, NullLogger<JiraIssueIntake>.Instance);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Labelled_issue_becomes_one_task_named_by_its_browse_url_and_the_label_comes_off()
    {
        var project = await ProjectAsync("[manual, jira]");
        _jira.Add("ORD-7", "Export orders", "As CSV, please.", "agent");

        Assert.Equal(1, (await _intake.PollAsync(Ct)).Created);
        Assert.Empty(_jira.Labels("ORD-7"));
        Assert.Contains("project = \"ORD\" AND labels = \"agent\"", _jira.LastJql, StringComparison.Ordinal);

        _jira.Label("ORD-7", "agent"); // a running task: the label only comes off again
        Assert.Equal(0, (await _intake.PollAsync(Ct)).Created);
        Assert.Empty(_jira.Labels("ORD-7"));

        var task = await _tasks.FindByExternalRefAsync(project.Id, TaskSource.Jira, Reference, Ct);
        Assert.Equal(("Export orders", "As CSV, please.", FactoryTaskStatus.Queued), (task!.Title, task.Description, task.Status));
        await _engine.AdmitAllAsync(Ct);
        var claim = await _broker.ClaimAsync("w", [Executor.Claude, Executor.Codex, Executor.Tool], Ct);
        Assert.Equal((task.Id, StepRef.Refinement), (claim!.TaskId, claim.Step));
    }

    [Fact]
    public async Task Project_without_jira_in_its_sources_or_a_project_key_is_not_polled()
    {
        await ProjectAsync("[manual]");
        await ProjectAsync("[jira]", projectKey: null);
        _jira.Add("ORD-7", "Export orders", "", "agent");

        Assert.Equal(IntakePass.None, await _intake.PollAsync(Ct));
        Assert.Null(_jira.LastJql);
    }

    [Fact]
    public async Task Questions_get_the_question_label_only_and_an_answer_in_the_inbox_takes_it_off()
    {
        var id = await WaitingTaskAsync();

        var first = await _intake.PollAsync(Ct);
        var second = await _intake.PollAsync(Ct);

        Assert.Equal((1, 0), (first.Labelled, second.Labelled));
        Assert.Equal(["agent-question"], _jira.Labels("ORD-7"));

        await _actions.AddAsync(id, HumanActionKind.AnswerQuestions,
            $$"""{"answers":{"q1":"REST","q2":"CSV"},"step_run_id":{{StepRunId(await _tasks.GetAsync(id, Ct))}}}""", "dana", Ct);
        await _engine.ApplyHumanActionsAsync(cancellationToken: Ct);
        Assert.Equal(FactoryTaskStatus.Running, (await _tasks.GetAsync(id, Ct))!.Status);

        Assert.Equal(1, (await _intake.PollAsync(Ct)).Labelled);
        Assert.Empty(_jira.Labels("ORD-7"));
    }

    [Fact]
    public async Task Trigger_label_on_a_waiting_task_only_comes_off_again()
    {
        var id = await WaitingTaskAsync();
        await _intake.PollAsync(Ct);

        _jira.Label("ORD-7", "agent");
        Assert.Equal(IntakePass.None, await _intake.PollAsync(Ct));

        Assert.Equal(FactoryTaskStatus.WaitingHuman, (await _tasks.GetAsync(id, Ct))!.Status);
        Assert.Equal(["agent-question"], _jira.Labels("ORD-7"));
    }

    [Fact]
    public async Task Search_hit_whose_issue_no_longer_has_the_label_is_not_taken()
    {
        var project = await ProjectAsync("[jira]");
        _jira.Add("ORD-7", "Export orders", "", "agent");
        _jira.StaleSearch = true;
        _jira.Labels("ORD-7").Clear();

        Assert.Equal(0, (await _intake.PollAsync(Ct)).Created);
        Assert.Null(await _tasks.FindByExternalRefAsync(project.Id, TaskSource.Jira, Reference, Ct));
    }

    [Fact]
    public async Task Done_task_gets_the_done_label_and_the_review_status_once()
    {
        var id = await WaitingTaskAsync();
        await _intake.PollAsync(Ct);
        await SetAsync(id, "status = 'done', waiting_kind = NULL, waiting = NULL, outcome = 'pr_open', pr_url = 'https://github.com/acme/orders-api/pull/3', finished_at = now()");

        await _intake.PollAsync(Ct);
        await _intake.PollAsync(Ct);

        Assert.Equal(["agent-done"], _jira.Labels("ORD-7"));
        Assert.Equal(["Under Review"], _jira.Transitions);

        _jira.Label("ORD-7", "agent");
        await _intake.PollAsync(Ct);
        Assert.Equal(["agent-done"], _jira.Labels("ORD-7"));
        Assert.Equal(["Under Review"], _jira.Transitions);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests, 1)]
    [InlineData(System.Net.HttpStatusCode.BadRequest, 0)]
    public async Task Busy_jira_gets_the_transition_again_and_a_refusal_does_not(System.Net.HttpStatusCode status, int retried)
    {
        var id = await WaitingTaskAsync();
        await SetAsync(id, "status = 'done', waiting_kind = NULL, waiting = NULL, outcome = 'pr_open', pr_url = 'https://github.com/acme/orders-api/pull/3', finished_at = now()");
        _jira.FailTransition = new JiraException("refused", status);

        await _intake.PollAsync(Ct);
        await _intake.PollAsync(Ct);

        Assert.Equal(["agent-done"], _jira.Labels("ORD-7"));
        Assert.Equal(retried, _jira.Transitions.Count);
    }

    [Fact]
    public async Task Stop_the_person_can_resolve_is_blocked_and_any_other_stop_failed()
    {
        var id = await WaitingTaskAsync();
        await SetAsync(id, "waiting_kind = 'stop', waiting = '{}', stop_code = 'critic_rejected', stop_reason = 'rejected'");
        await _intake.PollAsync(Ct);
        Assert.Equal(["agent-blocked"], _jira.Labels("ORD-7"));

        await SetAsync(id, "stop_code = 'fixes_exhausted', stop_reason = 'gates'");
        await _intake.PollAsync(Ct);
        Assert.Equal(["agent-failed"], _jira.Labels("ORD-7"));
    }

    [Fact]
    public async Task Failed_task_is_failed_on_the_issue_and_the_label_back_starts_a_new_attempt()
    {
        var project = await ProjectAsync("[jira]");
        _jira.Add("ORD-7", "Export orders", "", "agent");
        await _intake.PollAsync(Ct);
        var first = (await _tasks.FindByExternalRefAsync(project.Id, TaskSource.Jira, Reference, Ct))!;
        await SetAsync(first.Id, "status = 'stopped', outcome = 'stopped', stop_code = 'step_failed', finished_at = now()");

        await _intake.PollAsync(Ct);
        Assert.Equal(["agent-failed"], _jira.Labels("ORD-7"));

        _jira.Rewrite("ORD-7", "Export orders as CSV", "Only CSV.");
        _jira.Label("ORD-7", "agent");
        Assert.Equal(1, (await _intake.PollAsync(Ct)).Created);

        var second = (await _tasks.FindByExternalRefAsync(project.Id, TaskSource.Jira, Reference, Ct))!;
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal((FactoryTaskStatus.Queued, "Export orders as CSV", "Only CSV."), (second.Status, second.Title, second.Description));
        Assert.Empty(_jira.Labels("ORD-7"));
    }

    [Fact]
    public async Task Labels_named_in_the_profile_are_the_ones_used()
    {
        await ProjectAsync("[jira]", labels: "  labels: { trigger: factory, question: factory-asks }\n");
        _jira.Add("ORD-7", "Export orders", "As CSV, please.", "factory");
        await _intake.PollAsync(Ct);
        Assert.Contains("labels = \"factory\"", _jira.LastJql, StringComparison.Ordinal);
        Assert.Empty(_jira.Labels("ORD-7"));

        await _engine.AdmitAllAsync(Ct);
        var claim = await _broker.ClaimAsync("w", [Executor.Claude, Executor.Codex, Executor.Tool], Ct);
        Assert.True(await _broker.CompleteAsync(claim!, "w", StepVerdict.Questions, Questions, Ct));
        await _intake.PollAsync(Ct);
        Assert.Equal(["factory-asks"], _jira.Labels("ORD-7"));
    }

    private async Task<Project> ProjectAsync(string sources, string? projectKey = "ORD", string labels = "")
    {
        var jira = projectKey is null ? "" : $"  jira:\n    project_key: {projectKey}\n";
        var profile = ProfileLoader.FromYaml($"version: 4\ntasks:\n  sources: {sources}\n{jira}{labels}");
        Assert.True(profile.Profile is not null, string.Join("; ", profile.Errors.Select(e => e.Code)));
        return await _projects.AddAsync(
            new NewProject($"p{Guid.NewGuid():N}"[..10], "#5e6ad2", Domain.Scm.GitHub, "https://github.com/acme/orders-api", "main"), ProfileSource.Repo,
            profile.Document!.ToJsonString(), cancellationToken: Ct);
    }

    /// <summary>A task taken from issue ORD-7 whose Refinement asked two questions.</summary>
    private async Task<long> WaitingTaskAsync()
    {
        await ProjectAsync("[jira]");
        _jira.Add("ORD-7", "Export orders", "As CSV, please.", "agent");
        await _intake.PollAsync(Ct);
        await _engine.AdmitAllAsync(Ct);
        var claim = await _broker.ClaimAsync("w", [Executor.Claude, Executor.Codex, Executor.Tool], Ct);
        Assert.True(await _broker.CompleteAsync(claim!, "w", StepVerdict.Questions, Questions, Ct));
        var task = (await _tasks.GetAsync(claim!.TaskId, Ct))!;
        Assert.Equal(WaitingKind.Answers, task.WaitingKind);
        return task.Id;
    }

    private static long StepRunId(FactoryTask? task) =>
        System.Text.Json.Nodes.JsonNode.Parse(task!.WaitingJson!)!["step_run_id"]!.GetValue<long>();

    /// <summary>Moves a task to a state the test does not walk through step by step.</summary>
    private async Task SetAsync(long taskId, string set)
    {
        await using var command = _db.CreateCommand($"UPDATE tasks SET {set}, updated_at = now() WHERE id = @id");
        command.Parameters.AddWithValue("id", taskId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
    }

    /// <summary>A Jira site in memory: issues with labels and transitions.</summary>
    private sealed class FakeJira : IJiraClient
    {
        private readonly Dictionary<string, (JiraIssue Issue, List<string> Labels)> _issues = [];

        public Uri? Site { get; } = new("https://acme.atlassian.net/");

        public string? LastJql { get; private set; }

        /// <summary>The search answers from the issues as they were when added, like an index that has not caught up.</summary>
        public bool StaleSearch { get; set; }

        public List<string> Transitions { get; } = [];

        public void Add(string key, string summary, string description, params string[] labels) =>
            _issues[key] = (new JiraIssue(key, summary, description, labels, "new"), [.. labels]);

        public void Rewrite(string key, string summary, string description) =>
            _issues[key] = _issues[key] with { Issue = _issues[key].Issue with { Summary = summary, Description = description } };

        public void Label(string key, string label) => _issues[key].Labels.Add(label);

        public List<string> Labels(string key) => _issues[key].Labels;

        public Task<IReadOnlyList<JiraIssue>> SearchAsync(string jql, int limit, CancellationToken cancellationToken = default)
        {
            LastJql = jql;
            var trigger = jql.Split("labels = \"")[1].Split('"')[0];
            return Task.FromResult<IReadOnlyList<JiraIssue>>(
                [.. _issues.Values.Where(i => StaleSearch ? i.Issue.Labels.Contains(trigger) : i.Labels.Contains(trigger))
                    .Select(i => i.Issue with { Labels = [.. i.Labels] })]);
        }

        public Task<JiraIssue?> GetIssueAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_issues.TryGetValue(key, out var i) ? i.Issue with { Labels = [.. i.Labels] } : null);

        public Task UpdateLabelsAsync(string key, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken cancellationToken = default)
        {
            var labels = _issues[key].Labels;
            labels.RemoveAll(l => remove.Contains(l) && !add.Contains(l));
            labels.AddRange(add.Where(l => !labels.Contains(l)));
            return Task.CompletedTask;
        }

        /// <summary>Thrown by the next transition, then cleared.</summary>
        public JiraException? FailTransition { get; set; }

        public Task<bool> TransitionToAsync(string key, string status, CancellationToken cancellationToken = default)
        {
            if (FailTransition is { } failure)
            {
                FailTransition = null;
                throw failure;
            }

            Transitions.Add(status);
            return Task.FromResult(true);
        }

        public Task<JiraProject?> GetProjectAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<JiraProject?>(new JiraProject(key, key));
    }
}

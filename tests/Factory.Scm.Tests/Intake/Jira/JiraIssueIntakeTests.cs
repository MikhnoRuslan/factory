using System.Text.Json.Nodes;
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
/// The Jira intake on Factory DB (T-013): the trigger label hands an issue over and comes off; one result label at a
/// time shows how the task goes; adding the trigger again continues the same task with what people wrote.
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
        _intake = new JiraIssueIntake(_projects, new ProfileRepository(_db), _tasks, new HumanActionRepository(_db), new JiraIssueRepository(_db),
            _engine, _jira, new JiraIntakeOptions { FactoryUrl = "http://localhost:5180" }, NullLogger<JiraIssueIntake>.Instance);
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

        Assert.Equal(new IntakePass(0, 0, 0), await _intake.PollAsync(Ct));
        Assert.Null(_jira.LastJql);
    }

    [Fact]
    public async Task Questions_get_the_question_label_and_a_numbered_reply_counts_once_the_label_is_back()
    {
        var id = await WaitingTaskAsync();

        var first = await _intake.PollAsync(Ct);
        var second = await _intake.PollAsync(Ct);

        Assert.Equal((1, 0), (first.QuestionsPosted, second.QuestionsPosted));
        Assert.Equal(["agent-question"], _jira.Labels("ORD-7"));
        var question = Assert.Single(_jira.Comments("ORD-7"));
        Assert.Contains("1. Which API?\n2. CSV or JSON?", question.Text, StringComparison.Ordinal);
        Assert.Contains("http://localhost:5180/tasks/" + id, question.Text, StringComparison.Ordinal);

        _jira.Reply("ORD-7", "Dana", "1. REST\n2. CSV");
        Assert.Equal(0, (await _intake.PollAsync(Ct)).Answered); // the trigger label is the signal
        Assert.Equal(FactoryTaskStatus.WaitingHuman, (await _tasks.GetAsync(id, Ct))!.Status);

        _jira.Label("ORD-7", "agent");
        Assert.Equal(1, (await _intake.PollAsync(Ct)).Answered);

        var task = (await _tasks.GetAsync(id, Ct))!;
        Assert.Equal(FactoryTaskStatus.Running, task.Status);
        Assert.Empty(_jira.Labels("ORD-7"));
        var detail = JsonNode.Parse((await _tasks.ListEventsAsync(id, Ct)).Single(e => e.Kind == "answer_questions").DetailJson!)!;
        Assert.Equal(("REST", "CSV", "jira:Dana"),
            (detail["answers"]!["q1"]!.GetValue<string>(), detail["answers"]!["q2"]!.GetValue<string>(), detail["actor"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Reply_that_cannot_be_mapped_gets_a_notice_and_the_task_keeps_waiting()
    {
        var id = await WaitingTaskAsync();
        await _intake.PollAsync(Ct);

        _jira.Reply("ORD-7", "Dana", "REST, and CSV I think");
        _jira.Label("ORD-7", "agent");
        Assert.Equal(0, (await _intake.PollAsync(Ct)).Answered);

        Assert.Equal(FactoryTaskStatus.WaitingHuman, (await _tasks.GetAsync(id, Ct))!.Status);
        Assert.Equal(["agent-question"], _jira.Labels("ORD-7"));
        Assert.Contains("could not match", _jira.Comments("ORD-7")[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Question_comment_posted_before_a_restart_is_found_by_its_tag()
    {
        var id = await WaitingTaskAsync();
        var stepRunId = JsonNode.Parse((await _tasks.GetAsync(id, Ct))!.WaitingJson!)!["step_run_id"]!.GetValue<long>();
        _jira.Reply("ORD-7", "Stranger", "copied\n`" + JiraComments.QuestionsTag(stepRunId) + "`");
        _jira.Post("ORD-7", "asked before the restart\n`" + JiraComments.QuestionsTag(stepRunId) + "`");

        Assert.Equal(0, (await _intake.PollAsync(Ct)).QuestionsPosted);
        Assert.Equal(2, _jira.Comments("ORD-7").Count);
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
    public async Task Reply_that_quotes_the_factorys_comment_still_counts()
    {
        var id = await WaitingTaskAsync();
        await _intake.PollAsync(Ct);
        var question = _jira.Comments("ORD-7")[^1].Text;

        _jira.Reply("ORD-7", "Dana", string.Join('\n', question.Split('\n').Select(l => "> " + l)) + "\n\n1. REST\n2. CSV");
        _jira.Label("ORD-7", "agent");

        Assert.Equal(1, (await _intake.PollAsync(Ct)).Answered);
        Assert.Equal(FactoryTaskStatus.Running, (await _tasks.GetAsync(id, Ct))!.Status);
    }

    [Fact]
    public async Task Done_task_gets_the_done_label_a_comment_with_its_pull_request_and_the_review_status()
    {
        var id = await WaitingTaskAsync();
        await _intake.PollAsync(Ct);
        await SetAsync(id, "status = 'done', waiting_kind = NULL, waiting = NULL, outcome = 'pr_open', pr_url = 'https://github.com/acme/orders-api/pull/3', finished_at = now()");

        await _intake.PollAsync(Ct);
        await _intake.PollAsync(Ct);

        Assert.Equal(["agent-done"], _jira.Labels("ORD-7"));
        Assert.Equal(["Under Review"], _jira.Transitions);
        Assert.Contains("https://github.com/acme/orders-api/pull/3", _jira.Comments("ORD-7")[^1].Text, StringComparison.Ordinal);

        _jira.Label("ORD-7", "agent");
        await _intake.PollAsync(Ct);
        Assert.Equal(["agent-done"], _jira.Labels("ORD-7"));
        Assert.Contains("already done", _jira.Comments("ORD-7")[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stop_the_person_can_resolve_is_blocked_and_a_comment_with_the_label_restarts_the_same_task()
    {
        var id = await WaitingTaskAsync();
        await SetAsync(id, "waiting_kind = 'stop', waiting = '{}', stop_code = 'critic_rejected', stop_reason = 'rejected'");

        await _intake.PollAsync(Ct);
        Assert.Equal(["agent-blocked"], _jira.Labels("ORD-7"));
        Assert.Contains("cannot go on with this issue as written", _jira.Comments("ORD-7")[^1].Text, StringComparison.Ordinal);

        _jira.Label("ORD-7", "agent");
        await _intake.PollAsync(Ct);
        Assert.Contains("needs to know what to change", _jira.Comments("ORD-7")[^1].Text, StringComparison.Ordinal);
        Assert.Equal(FactoryTaskStatus.WaitingHuman, (await _tasks.GetAsync(id, Ct))!.Status);

        _jira.Reply("ORD-7", "Dana", "Only the CSV export, leave JSON for later.");
        _jira.Label("ORD-7", "agent");
        await _intake.PollAsync(Ct);

        Assert.Equal(FactoryTaskStatus.Running, (await _tasks.GetAsync(id, Ct))!.Status);
        Assert.Equal(StepRef.Implement, (await new HumanActionRepository(_db).ListStepRunsAsync(id, Ct))[^1].Step);
        var restart = JsonNode.Parse((await _tasks.ListEventsAsync(id, Ct)).Single(e => e.Kind == "resolve_stop").DetailJson!)!;
        Assert.Equal("Only the CSV export, leave JSON for later.", restart["hint"]!.GetValue<string>());
        Assert.Empty(_jira.Labels("ORD-7"));
    }

    [Fact]
    public async Task Issue_rewritten_after_a_failed_stop_restarts_with_its_new_text()
    {
        var id = await WaitingTaskAsync();
        await SetAsync(id, "waiting_kind = 'stop', waiting = '{}', stop_code = 'fixes_exhausted', stop_reason = 'gates'");
        await _intake.PollAsync(Ct);
        Assert.Equal(["agent-failed"], _jira.Labels("ORD-7"));

        _jira.Rewrite("ORD-7", "Export orders as CSV", "Only CSV.");
        _jira.Label("ORD-7", "agent");
        await _intake.PollAsync(Ct);

        var task = (await _tasks.GetAsync(id, Ct))!;
        Assert.Equal((FactoryTaskStatus.Running, "Export orders as CSV", "Only CSV."), (task.Status, task.Title, task.Description));
        Assert.Contains(await _tasks.ListEventsAsync(id, Ct), e => e.Kind == "text_updated");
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
        Assert.Contains("starts a new attempt", _jira.Comments("ORD-7")[^1].Text, StringComparison.Ordinal);

        _jira.Label("ORD-7", "agent");
        Assert.Equal(1, (await _intake.PollAsync(Ct)).Created);

        var second = (await _tasks.FindByExternalRefAsync(project.Id, TaskSource.Jira, Reference, Ct))!;
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(FactoryTaskStatus.Queued, second.Status);
        Assert.Empty(_jira.Labels("ORD-7"));
    }

    private async Task<Project> ProjectAsync(string sources, string? projectKey = "ORD")
    {
        var jira = projectKey is null ? "" : $"  jira:\n    project_key: {projectKey}\n";
        var profile = ProfileLoader.FromYaml($"version: 2\ntasks:\n  sources: {sources}\n{jira}");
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

    /// <summary>Moves a task to a state the test does not walk through step by step.</summary>
    private async Task SetAsync(long taskId, string set)
    {
        await using var command = _db.CreateCommand($"UPDATE tasks SET {set}, updated_at = now() WHERE id = @id");
        command.Parameters.AddWithValue("id", taskId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
    }

    /// <summary>A Jira site in memory: issues with labels, comments and transitions.</summary>
    private sealed class FakeJira : IJiraClient
    {
        private const string Myself = "factory-account";
        private readonly Dictionary<string, (JiraIssue Issue, List<string> Labels, List<JiraComment> Comments)> _issues = [];
        private long _nextId = 10000;

        public Uri? Site { get; } = new("https://acme.atlassian.net/");

        public string? LastJql { get; private set; }

        /// <summary>The search answers from the issues as they were when added, like an index that has not caught up.</summary>
        public bool StaleSearch { get; set; }

        public List<string> Transitions { get; } = [];

        public void Add(string key, string summary, string description, params string[] labels) =>
            _issues[key] = (new JiraIssue(key, summary, description, labels, "new"), [.. labels], []);

        public void Rewrite(string key, string summary, string description) =>
            _issues[key] = _issues[key] with { Issue = _issues[key].Issue with { Summary = summary, Description = description } };

        public void Label(string key, string label) => _issues[key].Labels.Add(label);

        public List<string> Labels(string key) => _issues[key].Labels;

        public List<JiraComment> Comments(string key) => _issues[key].Comments;

        public void Reply(string key, string author, string text) =>
            _issues[key].Comments.Add(new JiraComment(++_nextId, "acc-" + author, author, false, text, DateTimeOffset.UtcNow));

        public void Post(string key, string text) =>
            _issues[key].Comments.Add(new JiraComment(++_nextId, Myself, "Factory", false, text, DateTimeOffset.UtcNow));

        public Task<IReadOnlyList<JiraIssue>> SearchAsync(string jql, int limit, CancellationToken cancellationToken = default)
        {
            LastJql = jql;
            return Task.FromResult<IReadOnlyList<JiraIssue>>(
                [.. _issues.Values.Where(i => StaleSearch ? i.Issue.Labels.Contains("agent") : i.Labels.Contains("agent"))
                    .Select(i => i.Issue with { Labels = [.. i.Labels] })]);
        }

        public Task<JiraIssue?> GetIssueAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_issues.TryGetValue(key, out var i) ? i.Issue with { Labels = [.. i.Labels] } : null);

        public Task<IReadOnlyList<JiraComment>> ListCommentsAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<JiraComment>>([.. _issues[key].Comments]);

        public Task<JiraComment> AddCommentAsync(string key, JsonObject body, CancellationToken cancellationToken = default)
        {
            var comment = new JiraComment(++_nextId, Myself, "Factory", false, Adf.ToText(body), DateTimeOffset.UtcNow);
            _issues[key].Comments.Add(comment);
            return Task.FromResult(comment);
        }

        public Task UpdateLabelsAsync(string key, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken cancellationToken = default)
        {
            var labels = _issues[key].Labels;
            labels.RemoveAll(l => remove.Contains(l) && !add.Contains(l));
            labels.AddRange(add.Where(l => !labels.Contains(l)));
            return Task.CompletedTask;
        }

        public Task<bool> TransitionToAsync(string key, string status, CancellationToken cancellationToken = default)
        {
            Transitions.Add(status);
            return Task.FromResult(true);
        }

        public Task<JiraProject?> GetProjectAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<JiraProject?>(new JiraProject(key, key));

        public Task<string> MyselfAsync(CancellationToken cancellationToken = default) => Task.FromResult(Myself);
    }
}

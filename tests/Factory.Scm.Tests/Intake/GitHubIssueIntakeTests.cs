using System.Text.Json.Nodes;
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
/// The GitHub Issues intake on Factory DB (T-012): a labelled issue becomes a task once and reaches Refinement; its
/// questions go to the issue once; a numbered reply by someone entitled to answer resumes the task.
/// </summary>
public sealed class GitHubIssueIntakeTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Questions = """{"summary":"Export orders","questions":[{"id":"q1","text":"Which API?"},{"id":"q2","text":"CSV or JSON?"}]}""";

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
        _intake = new GitHubIssueIntake(_projects, new ProfileRepository(_db), _tasks, _actions, _engine, [_github], NullLogger<GitHubIssueIntake>.Instance);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Labelled_issue_becomes_one_task_that_reaches_refinement()
    {
        var project = await ProjectAsync("[manual, github]");
        _github.Issues.Add(new Issue(12, "Export orders", "As CSV, please.", "dana", "https://github.com/acme/orders-api/issues/12"));

        Assert.Equal(1, (await _intake.PollAsync(Ct)).Created);
        Assert.Equal(0, (await _intake.PollAsync(Ct)).Created);

        var task = await _tasks.FindByExternalRefAsync(project.Id, TaskSource.GitHub, "acme/orders-api#12", Ct);
        Assert.Equal(("Export orders", "As CSV, please.", FactoryTaskStatus.Queued), (task!.Title, task.Description, task.Status));
        Assert.Equal("factory", _github.ListedLabel);

        await _engine.AdmitAllAsync(Ct);
        var claim = await _broker.ClaimAsync("w", [Executor.Claude, Executor.Codex, Executor.Tool], Ct);
        Assert.Equal((task.Id, StepRef.Refinement), (claim!.TaskId, claim.Step));
    }

    [Fact]
    public async Task Project_without_github_in_its_sources_is_not_polled()
    {
        await ProjectAsync("[manual]");
        _github.Issues.Add(new Issue(12, "Export orders", "", "dana", "u"));

        Assert.Equal(new IntakePass(0, 0, 0), await _intake.PollAsync(Ct));
        Assert.Null(_github.ListedLabel);
    }

    [Fact]
    public async Task Questions_are_posted_once_and_a_numbered_reply_by_the_author_resumes_the_task()
    {
        var id = await WaitingTaskAsync();

        var first = await _intake.PollAsync(Ct);
        var second = await _intake.PollAsync(Ct);

        Assert.Equal((1, 0), (first.QuestionsPosted, second.QuestionsPosted));
        var question = Assert.Single(_github.Comments);
        Assert.Contains("1. Which API?\n2. CSV or JSON?", question.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Export orders", question.Body, StringComparison.Ordinal);
        Assert.Equal(FactoryTaskStatus.WaitingHuman, (await _tasks.GetAsync(id, Ct))!.Status);

        _github.Reply("stranger", "NONE", "1. SOAP\n2. XML");
        _github.Reply("dana", "NONE", "1. REST\n2. CSV");
        _github.Reply("ci", "OWNER", "1. GraphQL\n2. JSON", bot: true);

        Assert.Equal(1, (await _intake.PollAsync(Ct)).Answered);

        var task = (await _tasks.GetAsync(id, Ct))!;
        Assert.Equal(FactoryTaskStatus.Running, task.Status);
        var answered = (await _tasks.ListEventsAsync(id, Ct)).Single(e => e.Kind == "answer_questions");
        var detail = JsonNode.Parse(answered.DetailJson!)!;
        Assert.Equal(("REST", "CSV", "github:dana"),
            (detail["answers"]!["q1"]!.GetValue<string>(), detail["answers"]!["q2"]!.GetValue<string>(), detail["actor"]!.GetValue<string>()));
        Assert.Equal(StepRef.Planning, (await _actions.ListStepRunsAsync(id, Ct))[^1].Step);
    }

    [Fact]
    public async Task Reply_that_cannot_be_mapped_keeps_the_task_waiting_until_a_maintainer_answers()
    {
        var id = await WaitingTaskAsync();
        await _intake.PollAsync(Ct);

        _github.Reply("dana", "NONE", "REST, and CSV I think");
        Assert.Equal(0, (await _intake.PollAsync(Ct)).Answered);
        Assert.Equal(FactoryTaskStatus.WaitingHuman, (await _tasks.GetAsync(id, Ct))!.Status);
        Assert.DoesNotContain(await _tasks.ListEventsAsync(id, Ct), e => e.Kind == "answer_questions");

        _github.Reply("lee", "MEMBER", "1. REST\n2. CSV");
        Assert.Equal(1, (await _intake.PollAsync(Ct)).Answered);
        Assert.Equal(FactoryTaskStatus.Running, (await _tasks.GetAsync(id, Ct))!.Status);
    }

    [Fact]
    public async Task Question_comment_posted_before_a_restart_is_found_by_its_marker_and_not_posted_again()
    {
        var id = await WaitingTaskAsync();
        var waiting = JsonNode.Parse((await _tasks.GetAsync(id, Ct))!.WaitingJson!)!;
        var stepRunId = waiting["step_run_id"]!.GetValue<long>();

        // Posted, then the factory died before it recorded the comment.
        _github.Comments.Add(new IssueComment(1, "factory-bot", "COLLABORATOR", false,
            IssueQuestions.Comment(stepRunId, [new("q1", "Which API?"), new("q2", "CSV or JSON?")]), DateTimeOffset.UtcNow, "c1"));

        Assert.Equal(0, (await _intake.PollAsync(Ct)).QuestionsPosted);
        Assert.Single(_github.Comments);
        Assert.Contains(await _tasks.ListEventsAsync(id, Ct), e => e.Kind == GitHubIssueIntake.QuestionsPostedEvent && e.StepRunId == stepRunId);
    }

    [Fact]
    public async Task Marker_copied_by_a_stranger_does_not_stop_the_questions()
    {
        var id = await WaitingTaskAsync();
        var stepRunId = JsonNode.Parse((await _tasks.GetAsync(id, Ct))!.WaitingJson!)!["step_run_id"]!.GetValue<long>();
        _github.Reply("stranger", "NONE", IssueQuestions.Marker(stepRunId));

        Assert.Equal(1, (await _intake.PollAsync(Ct)).QuestionsPosted);
        Assert.Equal(2, _github.Comments.Count);
    }

    [Fact]
    public async Task Task_of_an_issue_that_lost_its_label_is_left_alone()
    {
        await WaitingTaskAsync();
        _github.Issues.Clear();

        Assert.Equal(new IntakePass(0, 0, 0), await _intake.PollAsync(Ct));
        Assert.Empty(_github.Comments);
    }

    private async Task<Project> ProjectAsync(string sources)
    {
        var profile = ProfileLoader.FromYaml($"version: 2\ntasks:\n  sources: {sources}\n  github:\n    trigger_label: factory\n");
        Assert.True(profile.Profile is not null, string.Join("; ", profile.Errors.Select(e => e.Code)));
        return await _projects.AddAsync(
            new NewProject($"p{Guid.NewGuid():N}"[..10], "#5e6ad2", Domain.Scm.GitHub, "https://github.com/acme/orders-api", "main"), ProfileSource.Repo,
            profile.Document!.ToJsonString(), cancellationToken: Ct);
    }

    /// <summary>A task taken from issue #12 whose Refinement asked two questions.</summary>
    private async Task<long> WaitingTaskAsync()
    {
        await ProjectAsync("[github]");
        _github.Issues.Add(new Issue(12, "Export orders", "As CSV, please.", "dana", "https://github.com/acme/orders-api/issues/12"));
        await _intake.PollAsync(Ct);
        await _engine.AdmitAllAsync(Ct);
        var claim = await _broker.ClaimAsync("w", [Executor.Claude, Executor.Codex, Executor.Tool], Ct);
        Assert.True(await _broker.CompleteAsync(claim!, "w", StepVerdict.Questions, Questions, Ct));
        var task = (await _tasks.GetAsync(claim!.TaskId, Ct))!;
        Assert.Equal(WaitingKind.Answers, task.WaitingKind);
        return task.Id;
    }

    /// <summary>Issue #12 of acme/orders-api and its comments, in memory.</summary>
    private sealed class FakeTracker : IIssueTracker
    {
        private long _nextId = 100;

        public List<Issue> Issues { get; } = [];

        public List<IssueComment> Comments { get; } = [];

        public string? ListedLabel { get; private set; }

        public Domain.Scm Kind => Domain.Scm.GitHub;

        public ScmRepository ParseRepository(string repoUrl) => new("acme", "orders-api");

        public void Reply(string author, string association, string body, bool bot = false) =>
            Comments.Add(new IssueComment(++_nextId, author, association, bot, body, DateTimeOffset.UtcNow, $"c{_nextId}"));

        public Task<IReadOnlyList<Issue>> ListOpenIssuesAsync(ScmRepository repository, string label, CancellationToken cancellationToken = default)
        {
            ListedLabel = label;
            return Task.FromResult<IReadOnlyList<Issue>>([.. Issues]);
        }

        public Task<IReadOnlyList<IssueComment>> ListCommentsAsync(
            ScmRepository repository, int number, DateTimeOffset? since, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IssueComment>>([.. Comments.Where(c => since is null || c.CreatedAt >= since)]);

        public Task<IssueComment> AddCommentAsync(ScmRepository repository, int number, string body, CancellationToken cancellationToken = default)
        {
            var comment = new IssueComment(++_nextId, "factory-bot", "COLLABORATOR", false, body, DateTimeOffset.UtcNow, $"c{_nextId}");
            Comments.Add(comment);
            return Task.FromResult(comment);
        }
    }
}

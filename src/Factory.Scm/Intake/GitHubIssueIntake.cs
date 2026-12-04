using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Profiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.Scm.Intake;

public sealed record GitHubIntakeOptions
{
    /// <summary><c>Factory:Intake:GitHub:Enabled</c>; off in tests that only need the API.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary><c>Factory:Intake:GitHub:Interval</c>: how often the projects' issues are read.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>What one pass of the intake did.</summary>
public sealed record IntakePass(int Created, int QuestionsPosted, int Answered)
{
    public static IntakePass operator +(IntakePass a, IntakePass b) =>
        new(a.Created + b.Created, a.QuestionsPosted + b.QuestionsPosted, a.Answered + b.Answered);
}

/// <summary>
/// Tasks from GitHub Issues by polling (T-012, ADR-0012, clarified 2026-12-02): a local factory is not reachable by
/// webhooks. Every pass reads, for each GitHub project whose profile lists <c>github</c> in <c>tasks.sources</c>, the
/// open issues with the profile's <c>tasks.github.trigger_label</c>:
/// <list type="bullet">
/// <item>an issue without a task becomes a queued task with the external reference <c>owner/repo#N</c> (idempotent);</item>
/// <item>a task of such an issue that waits for answers gets its Refinement questions as one issue comment, posted once
/// per Refinement run, and a later reply by the issue's author or a repository owner, member or collaborator that
/// numbers its answers (<see cref="IssueQuestions"/>) answers them.</item>
/// </list>
/// An issue that lost the label or was closed is left alone: the label is how a maintainer hands an issue to the factory.
/// </summary>
public sealed partial class GitHubIssueIntake(
    ProjectRepository projects,
    ProfileRepository profiles,
    TaskRepository tasks,
    HumanActionRepository actions,
    TaskEngine engine,
    IEnumerable<IIssueTracker> trackers,
    ILogger<GitHubIssueIntake> logger)
{
    /// <summary>The journal entry that records the question comment of a Refinement run.</summary>
    public const string QuestionsPostedEvent = "questions_posted";

    private static readonly HashSet<string> TrustedAssociations = new(["OWNER", "MEMBER", "COLLABORATOR"], StringComparer.Ordinal);

    private readonly HashSet<long> _warned = [];

    public async Task<IntakePass> PollAsync(CancellationToken cancellationToken)
    {
        var pass = new IntakePass(0, 0, 0);
        foreach (var project in await projects.ListAsync(cancellationToken))
        {
            try
            {
                if (await TriggerLabelAsync(project, cancellationToken) is { } label)
                {
                    pass += await PollProjectAsync(project, label, cancellationToken);
                }
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogProjectFailed(e, project.Name);
            }
        }

        return pass;
    }

    /// <summary>The label of a project that takes tasks from GitHub Issues; null when it does not.</summary>
    private async Task<string?> TriggerLabelAsync(Project project, CancellationToken cancellationToken)
    {
        var stored = await profiles.GetCurrentAsync(project.Id, cancellationToken);
        var profile = stored is null ? null : ProfileLoader.FromJson(stored.ProfileJson).Profile;
        if (profile is null || !profile.Tasks.Sources.Contains(TaskSourceKind.GitHub))
        {
            return null;
        }

        var label = profile.Tasks.GitHub?.TriggerLabel?.Trim();
        if (project.Scm != Domain.Scm.GitHub || string.IsNullOrEmpty(label))
        {
            if (_warned.Add(project.Id))
            {
                LogNotPolled(project.Name);
            }

            return null;
        }

        _warned.Remove(project.Id);
        return label;
    }

    private async Task<IntakePass> PollProjectAsync(Project project, string label, CancellationToken cancellationToken)
    {
        var tracker = trackers.FirstOrDefault(t => t.Kind == project.Scm)
            ?? throw new ScmException($"The factory has no issue tracker for {project.Scm}.");
        var repository = tracker.ParseRepository(project.RepoUrl);
        var issues = (await tracker.ListOpenIssuesAsync(repository, label, cancellationToken))
            .DistinctBy(i => i.Number) // a page boundary that shifts between two requests can repeat an issue
            .ToDictionary(i => Reference(repository, i.Number), StringComparer.Ordinal);

        var created = 0;
        foreach (var (reference, issue) in issues)
        {
            var (task, isNew) = await tasks.AddAsync(new NewTask(project.Id, TaskSource.GitHub, reference, issue.Title, issue.Body), cancellationToken);
            if (isNew)
            {
                created++;
                LogCreated(task.Id, reference);
            }
        }

        var posted = 0;
        var answered = 0;
        foreach (var task in await WaitingForAnswersAsync(project.Id, cancellationToken))
        {
            if (task.ExternalRef is null || !issues.TryGetValue(task.ExternalRef, out var issue))
            {
                continue;
            }

            try
            {
                var (questionsPosted, answersRead) = await ConverseAsync(tracker, repository, task, issue, cancellationToken);
                posted += questionsPosted ? 1 : 0;
                answered += answersRead ? 1 : 0;
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogConversationFailed(e, task.Id, task.ExternalRef);
            }
        }

        return new IntakePass(created, posted, answered);
    }

    private async Task<List<FactoryTask>> WaitingForAnswersAsync(long projectId, CancellationToken cancellationToken)
    {
        const int page = 200;
        var waiting = new List<FactoryTask>();
        for (var offset = 0; ; offset += page)
        {
            var listed = await tasks.ListAsync(new TaskFilter(projectId, [FactoryTaskStatus.WaitingHuman]), offset, page, cancellationToken);
            waiting.AddRange(listed.Items.Where(t => t is { Source: TaskSource.GitHub, WaitingKind: WaitingKind.Answers }));
            if (listed.Items.Count < page)
            {
                return waiting;
            }
        }
    }

    /// <summary>Posts the questions of the task's Refinement run once, then looks for a reply that answers them.</summary>
    private async Task<(bool Posted, bool Answered)> ConverseAsync(
        IIssueTracker tracker, ScmRepository repository, FactoryTask task, Issue issue, CancellationToken cancellationToken)
    {
        var waiting = task.WaitingJson is null ? null : JsonNode.Parse(task.WaitingJson);
        if (waiting?["step_run_id"] is not JsonValue runValue || !runValue.TryGetValue<long>(out var stepRunId))
        {
            return (false, false);
        }

        var questions = ReadQuestions(waiting["result"]?["questions"]);
        if (questions.Count == 0)
        {
            return (false, false);
        }

        var posted = false;
        var question = await PostedQuestionAsync(task.Id, stepRunId, cancellationToken);
        if (question is null)
        {
            // A restart between posting and recording finds the comment by its marker instead of posting it again. Only
            // a comment by someone with a role in the repository counts (the factory's account has one: it pushes),
            // so a stranger who copies the marker cannot suppress the questions.
            var marker = IssueQuestions.Marker(stepRunId);
            var comment = (await tracker.ListCommentsAsync(repository, issue.Number, null, cancellationToken))
                .FirstOrDefault(c => c.Body.Contains(marker, StringComparison.Ordinal) && TrustedAssociations.Contains(c.AuthorAssociation));
            if (comment is null)
            {
                comment = await tracker.AddCommentAsync(repository, issue.Number, IssueQuestions.Comment(stepRunId, questions), cancellationToken);
                posted = true;
                LogQuestionsPosted(task.Id, comment.Url);
            }

            await tasks.AppendEventAsync(task.Id, QuestionsPostedEvent, EventActor.System, stepRunId, new JsonObject
            {
                ["channel"] = "github",
                ["comment_id"] = comment.Id,
                ["comment_url"] = comment.Url,
                ["created_at"] = comment.CreatedAt,
            }.ToJsonString(), cancellationToken);
            question = (comment.Id, comment.CreatedAt);
        }

        // The newest reply that maps wins: a corrected reply replaces a malformed one. GitHub's since is by update time
        // and in whole seconds; the id decides what came after the question.
        var since = question.Value.CreatedAt.AddMinutes(-1);
        var replies = (await tracker.ListCommentsAsync(repository, issue.Number, since, cancellationToken))
            .Where(c => c.Id > question.Value.Id && IsTrusted(c, issue) && !c.Body.Contains(IssueQuestions.MarkerPrefix, StringComparison.Ordinal))
            .OrderByDescending(c => c.Id);
        foreach (var reply in replies)
        {
            if (IssueQuestions.ReadAnswers(reply.Body, questions) is not { } answers)
            {
                continue;
            }

            var payload = new JsonObject
            {
                ["answers"] = new JsonObject([.. answers.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)a.Value))]),
                ["step_run_id"] = stepRunId,
                ["comment_url"] = reply.Url,
            };
            await actions.AddAsync(task.Id, HumanActionKind.AnswerQuestions, payload.ToJsonString(), "github:" + reply.Author, cancellationToken);

            // Applied now, as the API does, so the next pass does not find the task still waiting.
            await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
            LogAnswered(task.Id, reply.Url);
            return (posted, true);
        }

        return (posted, false);
    }

    /// <summary>The question comment already recorded for this Refinement run.</summary>
    private async Task<(long Id, DateTimeOffset CreatedAt)?> PostedQuestionAsync(long taskId, long stepRunId, CancellationToken cancellationToken)
    {
        var recorded = (await tasks.ListEventsAsync(taskId, cancellationToken))
            .LastOrDefault(e => e.Kind == QuestionsPostedEvent && e.StepRunId == stepRunId && e.DetailJson is not null);
        var detail = recorded is null ? null : JsonNode.Parse(recorded.DetailJson!);
        return detail?["comment_id"] is JsonValue id && id.TryGetValue<long>(out var commentId)
            && detail["created_at"] is JsonValue at && at.TryGetValue<DateTimeOffset>(out var createdAt)
            ? (commentId, createdAt)
            : null;
    }

    /// <summary>
    /// Whose reply counts: the issue's author or someone with a role in the repository. Anyone can comment on a public
    /// issue; only they can answer for it. Bots never answer.
    /// </summary>
    private static bool IsTrusted(IssueComment comment, Issue issue) =>
        !comment.IsBot
        && (string.Equals(comment.Author, issue.Author, StringComparison.OrdinalIgnoreCase) || TrustedAssociations.Contains(comment.AuthorAssociation));

    internal static List<Question> ReadQuestions(JsonNode? questions) =>
        questions is not JsonArray items
            ? []
            : [.. items.OfType<JsonObject>()
                .Select(q => (Id: q["id"] is JsonValue id && id.TryGetValue<string>(out var i) ? i : null,
                    Text: q["text"] is JsonValue text && text.TryGetValue<string>(out var t) ? t : null))
                .Where(q => !string.IsNullOrWhiteSpace(q.Id) && !string.IsNullOrWhiteSpace(q.Text))
                .Select(q => new Question(q.Id!, q.Text!))];

    /// <summary>The external reference of an issue: <c>owner/repo#N</c>.</summary>
    public static string Reference(ScmRepository repository, int number) =>
        $"{repository}#{number.ToString(CultureInfo.InvariantCulture)}";

    [LoggerMessage(Level = LogLevel.Information, Message = "Task {TaskId} created from issue {Issue}")]
    private partial void LogCreated(long taskId, string issue);

    [LoggerMessage(Level = LogLevel.Information, Message = "Questions of task {TaskId} posted as {Comment}")]
    private partial void LogQuestionsPosted(long taskId, string comment);

    [LoggerMessage(Level = LogLevel.Information, Message = "Task {TaskId} answered by {Comment}")]
    private partial void LogAnswered(long taskId, string comment);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Project {Project} lists github in tasks.sources but is not polled: it needs a GitHub repository and tasks.github.trigger_label")]
    private partial void LogNotPolled(string project);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the issues of project {Project}; will retry")]
    private partial void LogProjectFailed(Exception exception, string project);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not ask or read the questions of task {TaskId} on {Issue}; will retry")]
    private partial void LogConversationFailed(Exception exception, long taskId, string? issue);
}

/// <summary>Runs <see cref="GitHubIssueIntake"/> every <see cref="GitHubIntakeOptions.Interval"/>.</summary>
public sealed partial class GitHubIssueIntakeWorker(GitHubIssueIntake intake, GitHubIntakeOptions options, ILogger<GitHubIssueIntakeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        LogStarted(options.Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var pass = await intake.PollAsync(stoppingToken);
                if (pass.Created + pass.QuestionsPosted + pass.Answered > 0)
                {
                    LogPass(pass.Created, pass.QuestionsPosted, pass.Answered);
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                // A database outage must not end the intake: the next pass retries.
                LogPassFailed(e);
            }

            await Task.Delay(options.Interval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "GitHub intake started: every {Interval}")]
    private partial void LogStarted(TimeSpan interval);

    [LoggerMessage(Level = LogLevel.Information, Message = "GitHub intake: {Created} tasks created, {Posted} question comments posted, {Answered} tasks answered")]
    private partial void LogPass(int created, int posted, int answered);

    [LoggerMessage(Level = LogLevel.Error, Message = "GitHub intake pass failed; will retry")]
    private partial void LogPassFailed(Exception exception);
}

public static class IntakeServiceCollectionExtensions
{
    /// <summary>The GitHub Issues intake; needs Factory DB, the queue (<c>AddFactoryOrchestrator</c>) and <c>AddFactoryScm</c>.</summary>
    public static IServiceCollection AddFactoryGitHubIntake(this IServiceCollection services, GitHubIntakeOptions options)
    {
        if (options.Interval <= TimeSpan.Zero || options.Interval > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Interval, "Factory:Intake:GitHub:Interval must be positive and at most a day.");
        }

        services.AddSingleton(options);
        services.TryAddSingleton<ProjectRepository>();
        services.TryAddSingleton<ProfileRepository>();
        services.TryAddSingleton<TaskRepository>();
        services.TryAddSingleton<HumanActionRepository>();
        services.AddSingleton<GitHubIssueIntake>();
        services.AddHostedService<GitHubIssueIntakeWorker>();
        return services;
    }
}

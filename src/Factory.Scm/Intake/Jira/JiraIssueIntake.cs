using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Factory.Scm.Intake.Jira;

public sealed record JiraIntakeOptions
{
    /// <summary><c>Factory:Intake:Jira:Enabled</c>; off in tests that only need the API.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary><c>Factory:Intake:Jira:Interval</c>: how often the projects' issues are read.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary><c>Factory:Url</c>: the factory's address people can open, for links to a task in comments; none when null.</summary>
    public string? FactoryUrl { get; init; }
}

/// <summary>What the issue shows of a task: a state key, the result label and the comment that goes with the state.</summary>
internal sealed record Shown(string State, string? Label, Func<JsonObject>? Comment, bool Transition);

/// <summary>
/// Tasks from Jira issues by polling the REST API (T-013, ADR-0012 clarified 2026-12-04): a local factory is not reachable
/// by webhooks. Every pass, for each project whose profile lists <c>jira</c> in <c>tasks.sources</c> and names
/// <c>tasks.jira.project_key</c>:
/// <list type="bullet">
/// <item>
/// the open issues of the Jira project with the trigger label (default <c>agent</c>) are taken: the factory takes the
/// label off (adding it again is the signal to go on) and either creates a task with the issue's browse URL as its
/// reference, or continues the issue's task with what people wrote after the factory's last comment: the answers to the
/// questions, changes to the plan, a hint after a STOP. An issue whose last task failed or was cancelled gets a new
/// attempt; one whose task is done gets a comment pointing to the result.
/// </item>
/// <item>
/// the issues of tasks that changed since get one result label at a time (<see cref="JiraIntakeNames"/>) and a comment:
/// <c>agent-question</c> while the task waits for answers or a plan approval, <c>agent-blocked</c> on a STOP the
/// person can resolve by saying more (the critic or the judge found nothing to take), <c>agent-failed</c> on a STOP
/// for failing checks or a failed task, <c>agent-done</c> plus the move to the review status once the pull request
/// or the branch is out.
/// </item>
/// </list>
/// </summary>
public sealed partial class JiraIssueIntake(
    ProjectRepository projects,
    ProfileRepository profiles,
    TaskRepository tasks,
    HumanActionRepository actions,
    JiraIssueRepository issues,
    TaskEngine engine,
    IJiraClient jira,
    JiraIntakeOptions options,
    ILogger<JiraIssueIntake> logger)
{
    /// <summary>The journal entry that records the question comment of a Refinement run, as on GitHub.</summary>
    public const string QuestionsPostedEvent = GitHubIssueIntake.QuestionsPostedEvent;

    /// <summary>A pass reads at most this many labelled issues per project; the rest wait for the next pass.</summary>
    private const int IssuesPerPass = 200;

    private readonly HashSet<long> _warned = [];

    public async Task<IntakePass> PollAsync(CancellationToken cancellationToken)
    {
        var pass = new IntakePass(0, 0, 0);
        foreach (var project in await projects.ListAsync(cancellationToken))
        {
            try
            {
                if (await SettingsAsync(project, cancellationToken) is { } settings)
                {
                    pass += await PollProjectAsync(project, settings.ProjectKey, settings.Names, jira.Site!, cancellationToken);
                }
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogProjectFailed(e, project.Name);
            }
        }

        return pass;
    }

    /// <summary>The Jira project and names of a project that takes tasks from Jira; null when it does not or cannot.</summary>
    private async Task<(string ProjectKey, JiraIntakeNames Names)?> SettingsAsync(Project project, CancellationToken cancellationToken)
    {
        var stored = await profiles.GetCurrentAsync(project.Id, cancellationToken);
        var profile = stored is null ? null : ProfileLoader.FromJson(stored.ProfileJson).Profile;
        if (profile is null || !profile.Tasks.Sources.Contains(TaskSourceKind.Jira))
        {
            return null;
        }

        var key = profile.Tasks.Jira?.ProjectKey?.Trim();
        var names = JiraIntakeNames.Of(profile.Tasks.Jira);
        var labels = names.ResultLabels.Append(names.Trigger).ToList();
        if (jira.Site is null || !JiraReference.IsProjectKey(key)
            || labels.Any(l => l.Any(char.IsWhiteSpace)) || labels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != labels.Count)
        {
            if (_warned.Add(project.Id))
            {
                LogNotPolled(project.Name);
            }

            return null;
        }

        _warned.Remove(project.Id);
        return (key!, names);
    }

    private async Task<IntakePass> PollProjectAsync(Project project, string projectKey, JiraIntakeNames names, Uri site, CancellationToken cancellationToken)
    {
        var pass = new IntakePass(0, 0, 0);
        foreach (var issue in (await jira.SearchAsync(TriggerJql(projectKey, names), IssuesPerPass, cancellationToken)).DistinctBy(i => i.Key))
        {
            try
            {
                pass += await TakeAsync(project, names, site, issue, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogIssueFailed(e, issue.Key);
            }
        }

        foreach (var (task, shown) in await issues.ListChangedAsync(project.Id, cancellationToken))
        {
            try
            {
                pass += await ShowAsync(task, shown, names, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogShowFailed(e, task.Id, task.ExternalRef);
            }
        }

        return pass;
    }

    /// <summary>The trigger label is on the issue: a new task, or the issue's task goes on.</summary>
    private async Task<IntakePass> TakeAsync(Project project, JiraIntakeNames names, Uri site, JiraIssue found, CancellationToken cancellationToken)
    {
        // The search index may lag behind the label edit of the last pass: only the issue itself says the label is back.
        if (await jira.GetIssueAsync(found.Key, cancellationToken) is not { } issue || !issue.Labels.Contains(names.Trigger, StringComparer.Ordinal))
        {
            return new IntakePass(0, 0, 0);
        }

        var reference = JiraReference.BrowseUrl(site, issue.Key);
        var task = await tasks.FindByExternalRefAsync(project.Id, TaskSource.Jira, reference, cancellationToken);
        if (task is null || task.Status is FactoryTaskStatus.Stopped or FactoryTaskStatus.Cancelled)
        {
            var (created, isNew) = await tasks.AddAsync(
                new NewTask(project.Id, TaskSource.Jira, reference, Title(issue), issue.Description), cancellationToken);
            // A result label of an earlier attempt goes with the trigger: the issue is in work now.
            await jira.UpdateLabelsAsync(issue.Key, [], [names.Trigger, .. names.ResultLabels], cancellationToken);
            if (!isNew)
            {
                return new IntakePass(0, 0, 0);
            }

            await issues.SaveAsync(created.Id, new JiraIssueState(Running, null, null, created.UpdatedAt), cancellationToken);
            LogCreated(created.Id, issue.Key);
            return new IntakePass(1, 0, 0);
        }

        var shown = await issues.GetAsync(task.Id, cancellationToken);
        var answered = false;
        JsonObject? notice = null;
        switch (task)
        {
            case { Status: FactoryTaskStatus.Done } or { WaitingKind: WaitingKind.PrReview }:
                notice = JiraComments.AlreadyDone(task.PrUrl, task.Branch, TaskUrl(task));
                break;
            case { WaitingKind: WaitingKind.Answers }:
                (answered, notice) = await AnswerAsync(task, issue.Key, shown, names, cancellationToken);
                break;
            case { WaitingKind: WaitingKind.PlanApproval }:
                await DecidePlanAsync(task, issue.Key, shown, cancellationToken);
                break;
            case { WaitingKind: WaitingKind.Stop }:
                notice = await RestartAsync(task, issue, shown, names, cancellationToken);
                break;
            case { Status: FactoryTaskStatus.Paused }:
                await ActAsync(task.Id, HumanActionKind.Resume, new JsonObject(), "jira", cancellationToken);
                break;
        }

        // Off before any notice: a notice that fails to post must not be posted again on every pass.
        await jira.UpdateLabelsAsync(issue.Key, [], [names.Trigger], cancellationToken);
        if (notice is not null)
        {
            await jira.AddCommentAsync(issue.Key, notice, cancellationToken);
        }

        return new IntakePass(0, 0, answered ? 1 : 0);
    }

    /// <summary>The newest reply after the question comment that numbers its answers like the questions answers them.</summary>
    private async Task<(bool Answered, JsonObject? Notice)> AnswerAsync(
        FactoryTask task, string key, JiraIssueState? shown, JiraIntakeNames names, CancellationToken cancellationToken)
    {
        var waiting = task.WaitingJson is null ? null : JsonNode.Parse(task.WaitingJson);
        var questions = GitHubIssueIntake.ReadQuestions(waiting?["result"]?["questions"]);
        if (waiting?["step_run_id"] is not JsonValue run || !run.TryGetValue<long>(out var stepRunId) || questions.Count == 0
            || shown?.State != QuestionState(stepRunId) || shown.CommentId is not { } asked)
        {
            return (false, null); // the questions are not on the issue yet: the next pass posts them
        }

        foreach (var reply in (await RepliesAsync(key, asked, cancellationToken)).AsEnumerable().Reverse())
        {
            if (IssueQuestions.ReadAnswers(reply.Text, questions) is not { } answers)
            {
                continue;
            }

            var payload = new JsonObject
            {
                ["answers"] = new JsonObject([.. answers.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)a.Value))]),
                ["step_run_id"] = stepRunId,
                ["comment_url"] = CommentUrl(task, reply.Id),
            };
            await ActAsync(task.Id, HumanActionKind.AnswerQuestions, payload, Actor(reply), cancellationToken);
            LogAnswered(task.Id, key);
            return (true, null);
        }

        return (false, JiraComments.AnswersUnreadable(questions.Count, names, TaskUrl(task)));
    }

    /// <summary>Comments after the plan comment ask for changes; none approves the plan.</summary>
    private async Task DecidePlanAsync(FactoryTask task, string key, JiraIssueState? shown, CancellationToken cancellationToken)
    {
        var waiting = task.WaitingJson is null ? null : JsonNode.Parse(task.WaitingJson);
        if (waiting?["step_run_id"] is not JsonValue run || !run.TryGetValue<long>(out var stepRunId)
            || shown?.State != PlanState(stepRunId) || shown.CommentId is not { } asked)
        {
            return;
        }

        var replies = await RepliesAsync(key, asked, cancellationToken);
        var feedback = string.Join("\n\n", replies.Select(r => r.Text.Trim()).Where(t => t.Length > 0));
        if (feedback.Length == 0)
        {
            await ActAsync(task.Id, HumanActionKind.ApprovePlan, new JsonObject { ["step_run_id"] = stepRunId }, "jira", cancellationToken);
        }
        else
        {
            await ActAsync(task.Id, HumanActionKind.RequestPlanChanges,
                new JsonObject { ["comment"] = feedback, ["step_run_id"] = stepRunId }, Actor(replies[^1]), cancellationToken);
        }
    }

    /// <summary>
    /// A STOP goes on as a restart: the comments after the factory's STOP comment are the hint, and an issue rewritten
    /// meanwhile replaces the task's text. With neither the factory asks for one.
    /// </summary>
    private async Task<JsonObject?> RestartAsync(
        FactoryTask task, JiraIssue issue, JiraIssueState? shown, JiraIntakeNames names, CancellationToken cancellationToken)
    {
        if (shown?.State != Desired(task, names).State)
        {
            return null; // the STOP is not on the issue yet: the person handed back something older
        }

        var replies = shown.CommentId is { } stopped ? await RepliesAsync(issue.Key, stopped, cancellationToken) : [];
        var rewritten = await issues.UpdateTaskTextAsync(task.Id, Title(issue), issue.Description, cancellationToken);
        var hint = string.Join("\n\n", replies.Select(r => r.Text.Trim()).Where(t => t.Length > 0));
        if (hint.Length == 0 && rewritten)
        {
            hint = "The issue was rewritten in Jira: work from its current text.";
        }

        if (hint.Length == 0)
        {
            return JiraComments.NeedsHint(names, TaskUrl(task));
        }

        await ActAsync(task.Id, HumanActionKind.ResolveStop, new JsonObject { ["action"] = "restart", ["hint"] = hint },
            replies.Count > 0 ? Actor(replies[^1]) : "jira", cancellationToken);
        return null;
    }

    /// <summary>People's comments after the factory's comment <paramref name="after"/>, oldest first.</summary>
    private async Task<List<JiraComment>> RepliesAsync(string key, long after, CancellationToken cancellationToken) =>
        [.. (await jira.ListCommentsAsync(key, cancellationToken))
            .Where(c => c.Id > after && !c.IsApp && !JiraComments.IsFactoryComment(c.Text))];

    /// <summary>Records the action and applies it now, as the API does, so the next pass does not find the task waiting.</summary>
    private async Task ActAsync(long taskId, HumanActionKind kind, JsonObject payload, string actor, CancellationToken cancellationToken)
    {
        await actions.AddAsync(taskId, kind, payload.ToJsonString(), actor, cancellationToken);
        await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
    }

    /// <summary>Brings the issue up to date with its task: the result label, the comment, the review status.</summary>
    private async Task<IntakePass> ShowAsync(FactoryTask task, JiraIssueState? before, JiraIntakeNames names, CancellationToken cancellationToken)
    {
        var key = JiraReference.KeyOf(task.ExternalRef);
        var shown = Desired(task, names);
        if (key is null || (before?.State == shown.State && before.Label == shown.Label))
        {
            await issues.SaveAsync(task.Id, (before ?? new JiraIssueState(shown.State, shown.Label, null, task.UpdatedAt)) with { TaskUpdatedAt = task.UpdatedAt },
                cancellationToken);
            return new IntakePass(0, 0, 0);
        }

        if (before is null || before.Label != shown.Label)
        {
            // The label the issue got last time comes off too, should the profile have renamed it since.
            string[] remove = before?.Label is { } old ? [.. names.ResultLabels, old] : [.. names.ResultLabels];
            await jira.UpdateLabelsAsync(key, shown.Label is null ? [] : [shown.Label], remove, cancellationToken);
        }

        // Before the comment: a move that failed is retried next pass, and a comment is not posted twice for it.
        if (shown.Transition)
        {
            try
            {
                if (!await jira.TransitionToAsync(key, names.ReviewStatus, cancellationToken))
                {
                    LogNoTransition(key, names.ReviewStatus);
                }
            }
            catch (JiraException e) when (e.Status is not null)
            {
                // A workflow that wants fields on the transition refuses it every time: the label and comment still go.
                LogTransitionFailed(e, key, names.ReviewStatus);
            }
        }

        long? commentId = null;
        var posted = 0;
        if (shown.State.StartsWith(QuestionPrefix, StringComparison.Ordinal))
        {
            (commentId, var isNew) = await PostQuestionsAsync(task, key, names, cancellationToken);
            posted = isNew ? 1 : 0;
        }
        else if (shown.Comment is not null)
        {
            commentId = (await jira.AddCommentAsync(key, shown.Comment(), cancellationToken)).Id;
        }

        await issues.SaveAsync(task.Id, new JiraIssueState(shown.State, shown.Label, commentId, task.UpdatedAt), cancellationToken);
        return new IntakePass(0, posted, 0);
    }

    /// <summary>
    /// The question comment of the waiting Refinement run, posted once: after a restart between posting and recording it
    /// is found by its tag, among the comments of the factory's own account.
    /// </summary>
    private async Task<(long CommentId, bool Posted)> PostQuestionsAsync(FactoryTask task, string key, JiraIntakeNames names, CancellationToken cancellationToken)
    {
        var waiting = JsonNode.Parse(task.WaitingJson!)!;
        var stepRunId = waiting["step_run_id"]!.GetValue<long>();
        var questions = GitHubIssueIntake.ReadQuestions(waiting["result"]?["questions"]);
        var tag = JiraComments.QuestionsTag(stepRunId);
        var myself = await jira.MyselfAsync(cancellationToken);
        var comment = (await jira.ListCommentsAsync(key, cancellationToken))
            .FirstOrDefault(c => c.AuthorAccountId == myself && JiraComments.HasTag(c.Text, tag));
        var posted = comment is null;
        comment ??= await jira.AddCommentAsync(key, JiraComments.Questions(stepRunId, questions, names, TaskUrl(task)), cancellationToken);
        if (posted)
        {
            LogQuestionsPosted(task.Id, key);
        }

        await tasks.AppendEventAsync(task.Id, QuestionsPostedEvent, EventActor.System, stepRunId, new JsonObject
        {
            ["channel"] = "jira",
            ["comment_id"] = comment.Id,
            ["comment_url"] = CommentUrl(task, comment.Id),
            ["created_at"] = comment.Created,
        }.ToJsonString(), cancellationToken);
        return (comment.Id, posted);
    }

    /// <summary>What the issue should show of the task now.</summary>
    internal Shown Desired(FactoryTask task, JiraIntakeNames names)
    {
        var url = TaskUrl(task);
        var waiting = task.WaitingJson is null ? null : JsonNode.Parse(task.WaitingJson);
        var stepRunId = waiting?["step_run_id"] is JsonValue run && run.TryGetValue<long>(out var id) ? id : 0;
        var since = (task.WaitingSince ?? task.UpdatedAt).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        return task switch
        {
            { Status: FactoryTaskStatus.WaitingHuman, WaitingKind: WaitingKind.Answers }
                when GitHubIssueIntake.ReadQuestions(waiting?["result"]?["questions"]).Count > 0 && stepRunId > 0 =>
                new Shown(QuestionState(stepRunId), names.Question, null, false),
            { Status: FactoryTaskStatus.WaitingHuman, WaitingKind: WaitingKind.PlanApproval } =>
                new Shown(PlanState(stepRunId), names.Question, () => JiraComments.PlanApproval(names, url), false),
            { Status: FactoryTaskStatus.WaitingHuman, WaitingKind: WaitingKind.Stop, StopCode: StopCode.CriticRejected or StopCode.JudgeUndecided } =>
                new Shown("blocked:" + since, names.Blocked, () => JiraComments.Stopped(task.StopCode, true, names, url), false),
            { Status: FactoryTaskStatus.WaitingHuman, WaitingKind: WaitingKind.Stop } =>
                new Shown("failed:" + since, names.Failed, () => JiraComments.Stopped(task.StopCode, false, names, url), false),
            { Status: FactoryTaskStatus.Done } or { Status: FactoryTaskStatus.WaitingHuman, WaitingKind: WaitingKind.PrReview } =>
                new Shown("done", names.Done, () => JiraComments.Done(task.PrUrl, task.Branch, task.Outcome == TaskOutcome.Merged, url), true),
            { Status: FactoryTaskStatus.Stopped } =>
                new Shown("ended", names.Failed, () => JiraComments.Ended(task.StopCode, false, names, url), false),
            { Status: FactoryTaskStatus.Cancelled } =>
                new Shown("cancelled", null, () => JiraComments.Ended(null, true, names, url), false),
            _ => new Shown(Running, null, null, false),
        };
    }

    private const string Running = "running";
    private const string QuestionPrefix = "question:";

    private static string QuestionState(long stepRunId) => QuestionPrefix + stepRunId.ToString(CultureInfo.InvariantCulture);

    private static string PlanState(long stepRunId) => "plan:" + stepRunId.ToString(CultureInfo.InvariantCulture);

    private string? TaskUrl(FactoryTask task) =>
        options.FactoryUrl is { Length: > 0 } root ? $"{root.TrimEnd('/')}/tasks/{task.Id.ToString(CultureInfo.InvariantCulture)}" : null;

    private static string CommentUrl(FactoryTask task, long commentId) =>
        $"{task.ExternalRef}?focusedCommentId={commentId.ToString(CultureInfo.InvariantCulture)}";

    private static string Actor(JiraComment comment) => "jira:" + (comment.AuthorName.Length > 0 ? comment.AuthorName : comment.AuthorAccountId);

    private static string Title(JiraIssue issue) => string.IsNullOrWhiteSpace(issue.Summary) ? issue.Key : issue.Summary.Trim();

    /// <summary>The open issues of the Jira project that carry the trigger label, oldest first.</summary>
    public static string TriggerJql(string projectKey, JiraIntakeNames names) =>
        $"project = {Quote(projectKey)} AND labels = {Quote(names.Trigger)} AND statusCategory != Done ORDER BY created ASC";

    /// <summary>A JQL string literal.</summary>
    internal static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    [LoggerMessage(Level = LogLevel.Information, Message = "Task {TaskId} created from Jira issue {Issue}")]
    private partial void LogCreated(long taskId, string issue);

    [LoggerMessage(Level = LogLevel.Information, Message = "Questions of task {TaskId} posted on {Issue}")]
    private partial void LogQuestionsPosted(long taskId, string issue);

    [LoggerMessage(Level = LogLevel.Information, Message = "Task {TaskId} answered on {Issue}")]
    private partial void LogAnswered(long taskId, string issue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Issue {Issue} has no transition to status {Status}; it stays where it is")]
    private partial void LogNoTransition(string issue, string status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Jira refused to move issue {Issue} to status {Status}; it stays where it is")]
    private partial void LogTransitionFailed(Exception exception, string issue, string status);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Project {Project} lists jira in tasks.sources but is not polled: it needs Factory:Jira (Site, Email, Token), a valid tasks.jira.project_key and distinct label names without spaces")]
    private partial void LogNotPolled(string project);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the Jira issues of project {Project}; will retry")]
    private partial void LogProjectFailed(Exception exception, string project);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not take Jira issue {Issue}; will retry")]
    private partial void LogIssueFailed(Exception exception, string issue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not bring the issue of task {TaskId} ({Issue}) up to date; will retry")]
    private partial void LogShowFailed(Exception exception, long taskId, string? issue);
}

/// <summary>Runs <see cref="JiraIssueIntake"/> every <see cref="JiraIntakeOptions.Interval"/>.</summary>
public sealed partial class JiraIssueIntakeWorker(JiraIssueIntake intake, JiraIntakeOptions options, ILogger<JiraIssueIntakeWorker> logger) : BackgroundService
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
                LogPassFailed(e);
            }

            await Task.Delay(options.Interval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Jira intake started: every {Interval}")]
    private partial void LogStarted(TimeSpan interval);

    [LoggerMessage(Level = LogLevel.Information, Message = "Jira intake: {Created} tasks created, {Posted} question comments posted, {Answered} tasks answered")]
    private partial void LogPass(int created, int posted, int answered);

    [LoggerMessage(Level = LogLevel.Error, Message = "Jira intake pass failed; will retry")]
    private partial void LogPassFailed(Exception exception);
}

public static class JiraIntakeServiceCollectionExtensions
{
    /// <summary>
    /// The Jira intake and its readiness check; needs Factory DB, the queue (<c>AddFactoryOrchestrator</c>). Credentials
    /// come from <see cref="JiraOptions.Section"/>.
    /// </summary>
    public static IServiceCollection AddFactoryJiraIntake(this IServiceCollection services, JiraIntakeOptions options)
    {
        if (options.Interval <= TimeSpan.Zero || options.Interval > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Interval, "Factory:Intake:Jira:Interval must be positive and at most a day.");
        }

        services.AddSingleton(options);
        services.AddOptions<JiraOptions>().BindConfiguration(JiraOptions.Section);
        services.AddHttpClient(JiraCloudClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(60));
        services.TryAddSingleton<IJiraClient>(provider =>
            new JiraCloudClient(provider.GetRequiredService<IOptions<JiraOptions>>(), provider.GetRequiredService<IHttpClientFactory>()));
        services.TryAddSingleton<ProjectRepository>();
        services.TryAddSingleton<ProfileRepository>();
        services.TryAddSingleton<TaskRepository>();
        services.TryAddSingleton<HumanActionRepository>();
        services.TryAddSingleton<JiraIssueRepository>();
        services.AddSingleton<JiraIssueIntake>();
        services.AddSingleton<Domain.Readiness.IReadinessCheck, JiraReadiness>();
        services.AddHostedService<JiraIssueIntakeWorker>();
        return services;
    }
}

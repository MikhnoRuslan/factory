using System.Net;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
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
}

/// <summary>
/// Tasks from Jira issues by polling the REST API (T-013, ADR-0012 clarified 2026-12-04): a local factory is not reachable
/// by webhooks. Every pass, for each project whose profile lists <c>jira</c> in <c>tasks.sources</c> and names
/// <c>tasks.jira.project_key</c>, with the same labels as GitHub Issues (<c>tasks.labels</c>, <see cref="IssueLabelNames"/>):
/// <list type="bullet">
/// <item>
/// the open issues of the Jira project with the trigger label (default <c>agent</c>) are taken: the factory takes the
/// label off and creates a task with the issue's browse URL as its reference. An issue whose last task failed or was
/// cancelled gets a new attempt; one whose task goes on keeps it (a paused task resumes).
/// </item>
/// <item>
/// the issues of tasks that changed since get one result label at a time (<see cref="IssueShown"/>), and a done task's
/// issue moves to the review status (<c>tasks.jira.review_status</c>, default Under Review).
/// </item>
/// </list>
/// The factory writes no comments: questions, plans and STOPs are answered in its Inbox, people learn of them by mail.
/// </summary>
public sealed partial class JiraIssueIntake(
    ProjectRepository projects,
    ProfileRepository profiles,
    TaskRepository tasks,
    HumanActionRepository actions,
    IssueLabelRepository labels,
    TaskEngine engine,
    IJiraClient jira,
    ILogger<JiraIssueIntake> logger)
{
    /// <summary>A pass reads at most this many labelled issues per project; the rest wait for the next pass.</summary>
    private const int IssuesPerPass = 200;

    private readonly HashSet<long> _warned = [];

    public async Task<IntakePass> PollAsync(CancellationToken cancellationToken)
    {
        var pass = IntakePass.None;
        foreach (var project in await projects.ListAsync(cancellationToken))
        {
            try
            {
                if (await SettingsAsync(project, cancellationToken) is { } settings)
                {
                    pass += await PollProjectAsync(project, settings, jira.Site!, cancellationToken);
                }
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogProjectFailed(e, project.Name);
            }
        }

        return pass;
    }

    private sealed record Settings(string ProjectKey, IssueLabelNames Names, string ReviewStatus);

    /// <summary>The Jira project and names of a project that takes tasks from Jira; null when it does not or cannot.</summary>
    private async Task<Settings?> SettingsAsync(Project project, CancellationToken cancellationToken)
    {
        var stored = await profiles.GetCurrentAsync(project.Id, cancellationToken);
        var profile = stored is null ? null : ProfileLoader.FromJson(stored.ProfileJson).Profile;
        if (profile is null || !profile.Tasks.Sources.Contains(TaskSourceKind.Jira))
        {
            return null;
        }

        var key = profile.Tasks.Jira?.ProjectKey?.Trim();
        if (jira.Site is null || !JiraReference.IsProjectKey(key))
        {
            if (_warned.Add(project.Id))
            {
                LogNotPolled(project.Name);
            }

            return null;
        }

        _warned.Remove(project.Id);
        return new Settings(key!, IssueLabelNames.Of(profile.Tasks.Labels), JiraIntake.ReviewStatusOf(profile.Tasks.Jira));
    }

    private async Task<IntakePass> PollProjectAsync(Project project, Settings settings, Uri site, CancellationToken cancellationToken)
    {
        var pass = IntakePass.None;
        foreach (var issue in (await jira.SearchAsync(TriggerJql(settings.ProjectKey, settings.Names), IssuesPerPass, cancellationToken)).DistinctBy(i => i.Key))
        {
            try
            {
                pass += await TakeAsync(project, settings.Names, site, issue, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogIssueFailed(e, issue.Key);
            }
        }

        foreach (var (task, before) in await labels.ListChangedAsync(project.Id, TaskSource.Jira, cancellationToken))
        {
            try
            {
                pass += await ShowAsync(task, before, settings, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogShowFailed(e, task.Id, task.ExternalRef);
            }
        }

        return pass;
    }

    /// <summary>The trigger label is on the issue: a new task, or the issue's task goes on.</summary>
    private async Task<IntakePass> TakeAsync(Project project, IssueLabelNames names, Uri site, JiraIssue found, CancellationToken cancellationToken)
    {
        // The search index may lag behind the label edit of the last pass: only the issue itself says the label is back.
        if (await jira.GetIssueAsync(found.Key, cancellationToken) is not { } issue || !issue.Labels.Contains(names.Trigger, StringComparer.Ordinal))
        {
            return IntakePass.None;
        }

        var reference = JiraReference.BrowseUrl(site, issue.Key);
        var task = await tasks.FindByExternalRefAsync(project.Id, TaskSource.Jira, reference, cancellationToken);
        if (task is null || task.Status is FactoryTaskStatus.Stopped or FactoryTaskStatus.Cancelled)
        {
            // Off before the task exists: a trigger that stayed on after a failed edit must not start another attempt
            // once this one ends. A result label of an earlier attempt goes with it: the issue is in work now.
            var earlier = task is null ? null : await labels.GetAsync(task.Id, cancellationToken);
            string[] off = earlier?.Label is { } old ? [names.Trigger, .. names.ResultLabels, old] : [names.Trigger, .. names.ResultLabels];
            await jira.UpdateLabelsAsync(issue.Key, [], off, cancellationToken);
            var (created, isNew) = await tasks.AddAsync(
                new NewTask(project.Id, TaskSource.Jira, reference, Title(issue), issue.Description), cancellationToken);
            if (!isNew)
            {
                return IntakePass.None;
            }

            await labels.SaveAsync(created.Id, new IssueLabelState(IssueShown.Running, null, created.UpdatedAt), cancellationToken);
            LogCreated(created.Id, issue.Key);
            return new IntakePass(1, 0);
        }

        if (task.Status == FactoryTaskStatus.Paused)
        {
            await actions.AddAsync(task.Id, HumanActionKind.Resume, new JsonObject().ToJsonString(), "jira", cancellationToken);
            await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
        }

        await jira.UpdateLabelsAsync(issue.Key, [], [names.Trigger], cancellationToken);
        return IntakePass.None;
    }

    /// <summary>Brings the issue up to date with its task: the result label, and the review status once it is done.</summary>
    private async Task<IntakePass> ShowAsync(FactoryTask task, IssueLabelState? before, Settings settings, CancellationToken cancellationToken)
    {
        var key = JiraReference.KeyOf(task.ExternalRef);
        var shown = IssueShown.Of(task, settings.Names);
        if (key is null || shown.IsShownBy(before))
        {
            await labels.SaveAsync(task.Id, (before ?? shown.Record(task)) with { TaskUpdatedAt = task.UpdatedAt }, cancellationToken);
            return IntakePass.None;
        }

        var edit = shown.NeedsLabelEdit(before);
        if (edit)
        {
            var (add, remove) = shown.LabelEdit(before, settings.Names);
            await jira.UpdateLabelsAsync(key, add, remove, cancellationToken);
        }

        // Before the record: a move that failed for want of an answer is retried next pass.
        if (shown.State == IssueShown.Done)
        {
            try
            {
                if (!await jira.TransitionToAsync(key, settings.ReviewStatus, cancellationToken))
                {
                    LogNoTransition(key, settings.ReviewStatus);
                }
            }
            catch (JiraException e) when (e.Status is { } status && status != HttpStatusCode.TooManyRequests && (int)status < 500)
            {
                // A workflow that wants fields on the transition refuses it every time: the label still goes. A busy or
                // failing Jira (429, 5xx) is thrown on, so the next pass moves the issue.
                LogTransitionFailed(e, key, settings.ReviewStatus);
            }
        }

        await labels.SaveAsync(task.Id, shown.Record(task), cancellationToken);
        return new IntakePass(0, edit ? 1 : 0);
    }

    private static string Title(JiraIssue issue) => string.IsNullOrWhiteSpace(issue.Summary) ? issue.Key : issue.Summary.Trim();

    /// <summary>The open issues of the Jira project that carry the trigger label, oldest first.</summary>
    public static string TriggerJql(string projectKey, IssueLabelNames names) =>
        $"project = {Quote(projectKey)} AND labels = {Quote(names.Trigger)} AND statusCategory != Done ORDER BY created ASC";

    /// <summary>A JQL string literal.</summary>
    internal static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    [LoggerMessage(Level = LogLevel.Information, Message = "Task {TaskId} created from Jira issue {Issue}")]
    private partial void LogCreated(long taskId, string issue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Issue {Issue} has no transition to status {Status}; it stays where it is")]
    private partial void LogNoTransition(string issue, string status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Jira refused to move issue {Issue} to status {Status}; it stays where it is")]
    private partial void LogTransitionFailed(Exception exception, string issue, string status);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Project {Project} lists jira in tasks.sources but is not polled: it needs Factory:Jira (Site, Email, Token) and a valid tasks.jira.project_key")]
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
                if (pass.Created + pass.Labelled > 0)
                {
                    LogPass(pass.Created, pass.Labelled);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Jira intake: {Created} tasks created, labels of {Labelled} issues changed")]
    private partial void LogPass(int created, int labelled);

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
        services.TryAddSingleton<IssueLabelRepository>();
        services.AddSingleton<JiraIssueIntake>();
        services.AddSingleton<Domain.Readiness.IReadinessCheck, JiraReadiness>();
        services.AddHostedService<JiraIssueIntakeWorker>();
        return services;
    }
}

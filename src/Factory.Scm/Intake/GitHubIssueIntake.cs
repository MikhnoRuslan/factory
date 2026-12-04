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

/// <summary>
/// Tasks from GitHub Issues by polling (T-012, ADR-0012, clarified 2026-12-04): a local factory is not reachable by
/// webhooks. Every pass, for each GitHub project whose profile lists <c>github</c> in <c>tasks.sources</c>, with the same
/// labels as Jira (<c>tasks.labels</c>, <see cref="IssueLabelNames"/>):
/// <list type="bullet">
/// <item>
/// the open issues with the trigger label (default <c>agent</c>) are taken: the factory takes the label off and creates
/// a task with the reference <c>owner/repo#N</c>. An issue whose last task failed or was cancelled gets a new attempt;
/// one whose task goes on keeps it (a paused task resumes).
/// </item>
/// <item>
/// the issues of tasks that changed since get one result label at a time (<see cref="IssueShown"/>).
/// </item>
/// </list>
/// The factory writes nothing else into an issue: questions, plans and STOPs are answered in its Inbox.
/// </summary>
public sealed partial class GitHubIssueIntake(
    ProjectRepository projects,
    ProfileRepository profiles,
    TaskRepository tasks,
    HumanActionRepository actions,
    IssueLabelRepository labels,
    TaskEngine engine,
    IEnumerable<IIssueTracker> trackers,
    ILogger<GitHubIssueIntake> logger)
{
    private readonly HashSet<long> _warned = [];

    public async Task<IntakePass> PollAsync(CancellationToken cancellationToken)
    {
        var pass = IntakePass.None;
        foreach (var project in await projects.ListAsync(cancellationToken))
        {
            try
            {
                if (await NamesAsync(project, cancellationToken) is { } names)
                {
                    pass += await PollProjectAsync(project, names, cancellationToken);
                }
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogProjectFailed(e, project.Name);
            }
        }

        return pass;
    }

    /// <summary>The labels of a project that takes tasks from GitHub Issues; null when it does not.</summary>
    private async Task<IssueLabelNames?> NamesAsync(Project project, CancellationToken cancellationToken)
    {
        var stored = await profiles.GetCurrentAsync(project.Id, cancellationToken);
        var profile = stored is null ? null : ProfileLoader.FromJson(stored.ProfileJson).Profile;
        if (profile is null || !profile.Tasks.Sources.Contains(TaskSourceKind.GitHub))
        {
            return null;
        }

        if (project.Scm != Domain.Scm.GitHub)
        {
            if (_warned.Add(project.Id))
            {
                LogNotPolled(project.Name);
            }

            return null;
        }

        _warned.Remove(project.Id);
        return IssueLabelNames.Of(profile.Tasks.Labels);
    }

    private async Task<IntakePass> PollProjectAsync(Project project, IssueLabelNames names, CancellationToken cancellationToken)
    {
        var tracker = trackers.FirstOrDefault(t => t.Kind == project.Scm)
            ?? throw new ScmException($"The factory has no issue tracker for {project.Scm}.");
        var repository = tracker.ParseRepository(project.RepoUrl);
        var pass = IntakePass.None;

        // A page boundary that shifts between two requests can repeat an issue.
        foreach (var issue in (await tracker.ListOpenIssuesAsync(repository, names.Trigger, cancellationToken)).DistinctBy(i => i.Number))
        {
            try
            {
                pass += await TakeAsync(project, tracker, repository, names, issue, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogIssueFailed(e, Reference(repository, issue.Number));
            }
        }

        foreach (var (task, before) in await labels.ListChangedAsync(project.Id, TaskSource.GitHub, cancellationToken))
        {
            try
            {
                pass += await ShowAsync(tracker, repository, task, before, names, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogShowFailed(e, task.Id, task.ExternalRef);
            }
        }

        return pass;
    }

    /// <summary>The trigger label is on the issue: a new task, or the issue's task goes on.</summary>
    private async Task<IntakePass> TakeAsync(
        Project project, IIssueTracker tracker, ScmRepository repository, IssueLabelNames names, Issue issue, CancellationToken cancellationToken)
    {
        var reference = Reference(repository, issue.Number);
        var task = await tasks.FindByExternalRefAsync(project.Id, TaskSource.GitHub, reference, cancellationToken);

        // A task that ended before the factory took its label off (T-012 left it on) is not a hand-back: its label just
        // comes off now, and adding it again starts a new attempt.
        var earlier = task is null ? null : await labels.GetAsync(task.Id, cancellationToken);
        if (task is null || (task.Status is FactoryTaskStatus.Stopped or FactoryTaskStatus.Cancelled && earlier is not null))
        {
            // Off before the task exists: a trigger that stayed on after a failed edit must not start another attempt
            // once this one ends. A result label of an earlier attempt goes with it: the issue is in work now.
            string[] off = earlier?.Label is { } old ? [names.Trigger, .. names.ResultLabels, old] : [names.Trigger, .. names.ResultLabels];
            await tracker.UpdateLabelsAsync(repository, issue.Number, [], off, cancellationToken);
            var (created, isNew) = await tasks.AddAsync(new NewTask(project.Id, TaskSource.GitHub, reference, issue.Title, issue.Body), cancellationToken);
            if (!isNew)
            {
                return IntakePass.None;
            }

            await labels.SaveAsync(created.Id, new IssueLabelState(IssueShown.Running, null, created.UpdatedAt), cancellationToken);
            LogCreated(created.Id, reference);
            return new IntakePass(1, 0);
        }

        if (task.Status == FactoryTaskStatus.Paused)
        {
            await actions.AddAsync(task.Id, HumanActionKind.Resume, new JsonObject().ToJsonString(), "github", cancellationToken);
            await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
        }

        await tracker.UpdateLabelsAsync(repository, issue.Number, [], [names.Trigger], cancellationToken);
        return IntakePass.None;
    }

    /// <summary>Brings the issue's result label up to date with its task.</summary>
    private async Task<IntakePass> ShowAsync(
        IIssueTracker tracker, ScmRepository repository, FactoryTask task, IssueLabelState? before, IssueLabelNames names, CancellationToken cancellationToken)
    {
        var shown = IssueShown.Of(task, names);
        var number = NumberOf(task.ExternalRef);
        var edit = number is not null && !shown.IsShownBy(before) && shown.NeedsLabelEdit(before);
        if (edit)
        {
            var (add, remove) = shown.LabelEdit(before, names);
            await tracker.UpdateLabelsAsync(repository, number!.Value, add, remove, cancellationToken);
        }

        await labels.SaveAsync(task.Id, number is null && before is not null ? before with { TaskUpdatedAt = task.UpdatedAt } : shown.Record(task),
            cancellationToken);
        return new IntakePass(0, edit ? 1 : 0);
    }

    /// <summary>The issue number of a reference <c>owner/repo#N</c>.</summary>
    public static int? NumberOf(string? reference) =>
        reference?.LastIndexOf('#') is int hash and >= 0
        && int.TryParse(reference.AsSpan(hash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : null;

    /// <summary>The external reference of an issue: <c>owner/repo#N</c>.</summary>
    public static string Reference(ScmRepository repository, int number) =>
        $"{repository}#{number.ToString(CultureInfo.InvariantCulture)}";

    [LoggerMessage(Level = LogLevel.Information, Message = "Task {TaskId} created from issue {Issue}")]
    private partial void LogCreated(long taskId, string issue);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Project {Project} lists github in tasks.sources but is not polled: it needs a GitHub repository")]
    private partial void LogNotPolled(string project);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the issues of project {Project}; will retry")]
    private partial void LogProjectFailed(Exception exception, string project);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not take issue {Issue}; will retry")]
    private partial void LogIssueFailed(Exception exception, string issue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not bring the labels of task {TaskId} ({Issue}) up to date; will retry")]
    private partial void LogShowFailed(Exception exception, long taskId, string? issue);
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
                if (pass.Created + pass.Labelled > 0)
                {
                    LogPass(pass.Created, pass.Labelled);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "GitHub intake: {Created} tasks created, labels of {Labelled} issues changed")]
    private partial void LogPass(int created, int labelled);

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
        services.TryAddSingleton<IssueLabelRepository>();
        services.AddSingleton<GitHubIssueIntake>();
        services.AddHostedService<GitHubIssueIntakeWorker>();
        return services;
    }
}

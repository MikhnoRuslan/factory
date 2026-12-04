using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Memory;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Domain.Risk;
using Factory.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.Scm.Publishing;

public enum PublishRunResult
{
    Published,
    Lost,
}

public sealed record PublishOptions
{
    /// <summary>Lease of a claimed step; heartbeats go three times per lease.</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>The factory's UI as people open it (<c>http://localhost:5180</c>); a pull request links its task there. Null: no link.</summary>
    public string? FactoryUrl { get; init; }

    /// <summary>How often open pull requests are checked for a merge or a head that moved.</summary>
    public TimeSpan WatchInterval { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Publish PR (T-019, ADR-0013): pushes the task branch, opens or updates its pull request with the release notes,
/// the acceptance report and the project's checklist, requests reviewers and, only under <c>merge: auto_merge</c>,
/// merges it with the release notes as the commit message. The step's result tells the route the pull request and
/// whether it was merged. A high-risk change is never merged by the factory (T-041): its pull request waits for a
/// person, and its text says why, how the change was checked, how to revert it and who decided what.
/// </summary>
public sealed partial class PublishRunner(
    StepWorkspaces stepWorkspaces,
    StepBroker broker,
    TaskRepository tasks,
    ProjectRepository projects,
    ProfileRepository profiles,
    HumanActionRepository steps,
    AcceptanceReportRepository reports,
    ScmGateway gateway,
    PublishOptions options,
    ILogger<PublishRunner> logger,
    WorkspaceManager? git = null)
{
    public async Task<PublishRunResult> RunAsync(ClaimedStep claim, string worker, CancellationToken cancellationToken)
    {
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lease = StepLease.KeepAsync(broker, claim, worker, options.Lease, lost);
        try
        {
            await using var prepared = await stepWorkspaces.PrepareAsync(claim, worker, lost.Token);
            if (prepared is null)
            {
                return PublishRunResult.Lost;
            }

            var task = await tasks.GetAsync(claim.TaskId, lost.Token) ?? throw new InvalidOperationException($"Task {claim.TaskId} is gone.");
            var project = await projects.GetAsync(task.ProjectId, lost.Token) ?? throw new InvalidOperationException($"Project {task.ProjectId} is gone.");
            var stored = await profiles.GetVersionAsync(task.ProjectId, claim.ProfileVersion, lost.Token)
                ?? throw new InvalidOperationException($"Project {task.ProjectId} has no profile version {claim.ProfileVersion}.");
            var profile = ProfileLoader.FromJson(stored.ProfileJson).Profile
                ?? throw new InvalidOperationException($"Stored profile {claim.ProfileVersion} of project {task.ProjectId} is invalid.");

            var runs = await steps.ListStepRunsAsync(task.Id, lost.Token);
            var releaseNotes = runs.LastOrDefault(r => r.Step == StepRef.ReleaseNotes && r.Status == StepRunStatus.Succeeded)?.ResultJson;
            var acceptance = (await reports.ListAsync(task.Id, lost.Token)).LastOrDefault(r => r.Passed);
            var markdown = acceptance is null ? null : JsonNode.Parse(acceptance.ReportJson)?["markdown"]?.GetValue<string>();
            var taskUrl = options.FactoryUrl is null ? null : $"{options.FactoryUrl.TrimEnd('/')}/tasks/{task.Id.ToString(CultureInfo.InvariantCulture)}";
            var review = runs.LastOrDefault(r => r.Step == StepRef.SecurityReview && r.Status == StepRunStatus.Succeeded && r.ResultJson is not null);
            var leftToPerson = DecisionFinding.Of(review is null ? null : JsonNode.Parse(review.ResultJson!) as JsonObject);
            var risk = await RiskAsync(task, profile, prepared.Workspace, leftToPerson, lost.Token);
            var held = HoldsMerge(risk, profile.Release);
            var evidence = Evidence(task, risk, runs, await tasks.ListEventsAsync(task.Id, lost.Token), held, leftToPerson);
            var text = PullRequestTextBuilder.Build(task, releaseNotes, markdown, prepared.Workspace.Path, taskUrl, evidence);
            var release = held ? profile.Release with { Merge = MergePolicy.PrOnly } : profile.Release;

            var published = await gateway.PublishAsync(
                new PublishRequest(project, prepared.Workspace, text.Title, text.Body, release, text.Commit, acceptance?.Commit), lost.Token);
            await tasks.SetPushedAsync(task.Id, published.Commit, lost.Token);
            var merge = published.Merge is null ? "pr_only" : published.Merge.Outcome.ToString();
            LogPublished(task.Id, published.PullRequest.Url, merge);

            var result = new JsonObject
            {
                ["pr_url"] = published.PullRequest.Url,
                ["pr_number"] = published.PullRequest.Number,
                ["commit"] = published.Commit,
                ["merged"] = published.Merge?.Outcome == MergeOutcome.Merged || published.PullRequest.State == PullRequestState.Merged,
                ["merge_outcome"] = published.Merge is null ? null : JsonNamingPolicy.SnakeCaseLower.ConvertName(published.Merge.Outcome.ToString()),
                ["merge_detail"] = published.Merge?.Detail,
                ["reviewers_error"] = published.ReviewersError,
                ["merge_held"] = held ? "high_risk" : null,
            };
            return await broker.CompleteAsync(claim, worker, StepVerdict.Done, result.ToJsonString(), cancellationToken)
                ? PublishRunResult.Published
                : PublishRunResult.Lost;
        }
        catch (OperationCanceledException) when (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return PublishRunResult.Lost;
        }
        finally
        {
            await lost.CancelAsync();
            await lease;
        }
    }

    /// <summary>
    /// The profile merges automatically, but the change is high risk (T-041; a security finding left to a person makes
    /// it so): the pull request waits for a person.
    /// </summary>
    public static bool HoldsMerge(RiskAssessment? risk, ReleaseSettings release) =>
        release.Merge == MergePolicy.AutoMerge && risk?.Level == RiskLevel.High;

    /// <summary>
    /// The risk the merge follows: the task's, or, for a task that reached Publish without one (it was under way when
    /// risk came in), the change it publishes assessed now; a finding left to a person always makes it high.
    /// </summary>
    private async Task<RiskAssessment?> RiskAsync(
        FactoryTask task, FactoryProfile profile, TaskWorkspace workspace, IReadOnlyList<DecisionFinding> leftToPerson, CancellationToken cancellationToken)
    {
        var risk = RiskAssessment.FromJson(task.RiskJson);
        if (risk is null && git is not null)
        {
            risk = RiskClassifier.Assess(
                await git.ChangedFileStatsAsync(workspace, workspace.BaseCommit, cancellationToken: cancellationToken), RiskSettings.Of(profile));
        }

        return leftToPerson.Count == 0 ? risk : RiskAssessment.WithReasons(risk, DecisionFinding.Reasons(leftToPerson));
    }

    /// <summary>
    /// What the pull request tells about how the change was made (T-041), from the task, its step runs and its journal:
    /// the risk, the critic rounds and fixes, the new tests and the people's decisions. Only the latest attempt's
    /// runs count after a restart; decisions of every attempt are listed.
    /// </summary>
    public static PullRequestEvidence Evidence(
        FactoryTask task, RiskAssessment? risk, IReadOnlyList<StepRun> runs, IReadOnlyList<TaskEvent> events, bool mergeHeld,
        IReadOnlyList<DecisionFinding>? leftToPerson = null)
    {
        // A restart begins again from the base commit: runs before it are not in the change.
        var restart = events.Where(e => e.Kind == "resolve_stop" && e.DetailJson is not null)
            .Select(e => JsonNode.Parse(e.DetailJson!)?["after_step_run"] is JsonValue after && after.TryGetValue<long>(out var id) ? id : 0)
            .DefaultIfEmpty(0)
            .Max();
        var done = runs.Where(r => r.Id > restart && r.Status == StepRunStatus.Succeeded && r.ResultJson is not null).ToList();
        // A taken round reset the branch to its commit: tests of later rounds are not in the change.
        var tests = done.Where(r => r.Step == StepRef.WriteTests && (task.ChosenRound is null || r.Fix is not null || r.Round <= task.ChosenRound))
            .SelectMany(r => JsonNode.Parse(r.ResultJson!)?["tests"] as JsonArray ?? [])
            .Select(t => t is JsonObject o && o["name"]?.ToString() is { Length: > 0 } name
                ? o["file"]?.ToString() is { Length: > 0 } file ? $"{name} (`{file}`)" : name
                : null)
            .OfType<string>()
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var reviews = done.Where(r => r.Step.Kind == StepKind.Critic).ToList();
        var rounds = reviews.Count(r => r.Fix is null);
        var paired = reviews.Count(r => JsonNode.Parse(r.ResultJson!)?["reviewers"] is JsonArray { Count: > 1 });

        var decisions = new List<HumanDecision>();
        foreach (var e in events.Where(e => e.Actor == EventActor.Human))
        {
            var detail = e.DetailJson is null ? null : JsonNode.Parse(e.DetailJson);
            var actor = detail?["actor"] is JsonValue a && a.TryGetValue<string>(out var name) ? name : "someone";
            var action = e.Kind == "resolve_stop" ? detail?["action"]?.ToString() : e.Kind;
            if (action is "approve_plan" or "request_plan_changes" or "answer_questions" or "take_round" or "restart")
            {
                var round = detail?["round"] is JsonValue r && r.TryGetValue<int>(out var number) ? number : (int?)null;
                decisions.Add(new HumanDecision(e.At, actor, action, action == "take_round" ? round : null));
            }
        }

        return new PullRequestEvidence(risk, mergeHeld, rounds, task.FixCount, task.ChosenRound, paired, tests, decisions, leftToPerson);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Task {TaskId} published as {PullRequest}: {Merge}")]
    private partial void LogPublished(long taskId, string pullRequest, string merge);
}

/// <summary>The SCM loop: claims Publish PR steps and runs them.</summary>
public sealed partial class PublishWorker(PublishRunner runner, StepBroker broker, PublishWorkerOptions options, ILogger<PublishWorker> logger) : BackgroundService
{
    private static readonly Executor[] Executors = [Executor.Tool];

    private static readonly StepKind[] Kinds = [StepKind.Publish];

    private readonly string _id = $"{Environment.MachineName}-publish-{Guid.NewGuid().ToString("N")[..6]}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            ClaimedStep? claim = null;
            try
            {
                claim = await broker.ClaimAsync(_id, Executors, Kinds, stoppingToken);
                if (claim is null)
                {
                    await Task.Delay(options.PollInterval, stoppingToken);
                    continue;
                }

                var result = await runner.RunAsync(claim, _id, stoppingToken);
                LogFinished(_id, claim.TaskId, result);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogCrashed(e, _id);
                if (claim is not null)
                {
                    try
                    {
                        // A branch someone else moved is not fixed by a retry: the task stops for a human (T-047).
                        await (e is BranchConflictException
                            ? broker.FailAsync(claim, _id, e.Message, StopCode.BranchConflict, CancellationToken.None)
                            : broker.FailAsync(claim, _id, $"{e.GetType().Name}: {e.Message}", CancellationToken.None));
                    }
                    catch (Exception failError)
                    {
                        // The lease expires and the step is retried anyway.
                        LogCrashed(failError, _id);
                    }
                }

                await Task.Delay(options.PollInterval, stoppingToken);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Worker} finished Publish PR of task {TaskId}: {Result}")]
    private partial void LogFinished(string worker, long taskId, PublishRunResult result);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Worker} failed to publish a task")]
    private partial void LogCrashed(Exception exception, string worker);
}

public sealed record PublishWorkerOptions
{
    /// <summary>Off in tests that only need the API (<c>Factory:Publish:Enabled</c>).</summary>
    public bool Enabled { get; init; } = true;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Follows the pull requests of finished tasks: a merged one turns the task's outcome to <c>merged</c>. A pull request
/// waiting for the SCM's auto-merge whose head moved away from the accepted commit (someone pushed to the task branch)
/// gets its auto-merge turned off: an unaccepted commit must not be merged by the factory's decision.
/// </summary>
public sealed partial class PullRequestWatcher(
    TaskRepository tasks,
    ProjectRepository projects,
    ScmGateway gateway,
    PublishOptions options,
    PublishWorkerOptions worker,
    ILogger<PullRequestWatcher> logger,
    MemoryRepository? memory = null)
    : BackgroundService
{
    /// <summary>Review comments of one pull request taken into memory at most: the points made, not a whole thread.</summary>
    private const int MaxReviewComments = 30;

    /// <summary>One pass over the open pull requests; returns how many tasks it changed.</summary>
    public async Task<int> CheckAsync(CancellationToken cancellationToken)
    {
        var changed = 0;
        foreach (var (task, publishJson) in await tasks.ListOpenPullRequestsAsync(cancellationToken))
        {
            try
            {
                changed += await CheckAsync(task, publishJson, cancellationToken) ? 1 : 0;
            }
            catch (Exception e) when (e is ScmException or HttpRequestException or System.Text.Json.JsonException
                || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                LogCheckFailed(e, task.Id);
            }
        }

        return changed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!worker.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                LogSweepFailed(e);
            }

            await Task.Delay(options.WatchInterval, stoppingToken);
        }
    }

    private async Task<bool> CheckAsync(FactoryTask task, string? publishJson, CancellationToken cancellationToken)
    {
        var publish = publishJson is null ? null : JsonNode.Parse(publishJson);
        if (publish?["pr_number"] is not JsonValue numberValue || !numberValue.TryGetValue<int>(out var number))
        {
            return false;
        }

        var project = await projects.GetAsync(task.ProjectId, cancellationToken);
        if (project is null)
        {
            return false;
        }

        var provider = gateway.For(project.Scm);
        var repository = provider.ParseRepository(project.RepoUrl);
        var pull = await provider.GetPullRequestAsync(repository, number, cancellationToken);
        var accepted = publish["commit"]?.GetValue<string>();
        if (pull.State == PullRequestState.Merged)
        {
            // Between two checks a push and green checks can let the SCM's auto-merge take a head nobody accepted.
            if (accepted is not null && pull.HeadCommit != accepted)
            {
                await tasks.AppendEventAsync(task.Id, "merged_unaccepted_head", EventActor.System,
                    detailJson: new JsonObject { ["accepted"] = accepted, ["head"] = pull.HeadCommit, ["pr_url"] = pull.Url }.ToJsonString(),
                    cancellationToken: cancellationToken);
            }

            // The review goes to memory before the task is marked merged: when that fails, the next check tries again.
            // Comments taken twice are the same text about the same paths, which the curator's rules merge.
            if (memory is not null && await ReviewCandidatesAsync(task, provider, repository, number, cancellationToken) is { Count: > 0 } review)
            {
                await memory.AddCandidatesAsync(task.Id, null, review, cancellationToken);
            }

            return await tasks.MarkMergedAsync(task.Id, cancellationToken);
        }

        var queued = publish["merge_outcome"]?.GetValue<string>() == "queued";
        if (pull.State != PullRequestState.Open || !queued || accepted is null || pull.HeadCommit == accepted)
        {
            return false;
        }

        var events = await tasks.ListEventsAsync(task.Id, cancellationToken);
        if (events.Any(e => e.Kind == "auto_merge_disabled"))
        {
            return false;
        }

        await provider.DisableAutoMergeAsync(repository, number, cancellationToken);
        await tasks.AppendEventAsync(task.Id, "auto_merge_disabled", EventActor.System,
            detailJson: new JsonObject { ["accepted"] = accepted, ["head"] = pull.HeadCommit, ["pr_url"] = pull.Url }.ToJsonString(),
            cancellationToken: cancellationToken);
        LogAutoMergeDisabled(task.Id, pull.Url);
        return true;
    }

    /// <summary>
    /// What reviewers said on the merged pull request, as candidates for project memory (ADR-0018): the comment is the
    /// evidence; the curator decides what is knowledge about the project. A pull request the factory merged itself
    /// right after opening it had no review, so only merges this watcher sees bring comments.
    /// </summary>
    private static async Task<IReadOnlyList<NewCandidate>> ReviewCandidatesAsync(
        FactoryTask task, IScmProvider provider, ScmRepository repository, int number, CancellationToken cancellationToken) =>
        [.. (await provider.ListReviewCommentsAsync(repository, number, cancellationToken)).Take(MaxReviewComments).Select(c => new NewCandidate(
            new FactSource(FactSourceKind.PrReview, task.Id, Author: c.Author), null, "Review", c.Body,
            c.Path is null ? [] : [c.Path],
            [new Evidence(EvidenceKind.PrComment, c.Url.Length > 0 ? c.Url : $"pull request {number}", c.Body)]))];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Turned off auto-merge of {PullRequest} (task {TaskId}): its head is no longer the accepted commit")]
    private partial void LogAutoMergeDisabled(long taskId, string pullRequest);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check the pull request of task {TaskId}; will retry")]
    private partial void LogCheckFailed(Exception exception, long taskId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pull request check failed; will retry")]
    private partial void LogSweepFailed(Exception exception);
}

public static class PublishServiceCollectionExtensions
{
    /// <summary>Publish PR and the pull request watcher; needs Factory DB, the queue, the workspaces and <c>AddFactoryScm</c>.</summary>
    public static IServiceCollection AddFactoryPublishing(this IServiceCollection services, Func<IServiceProvider, PublishOptions> options, PublishWorkerOptions? worker = null)
    {
        services.AddSingleton(options);
        services.AddSingleton(worker ?? new PublishWorkerOptions());
        services.AddSingleton<ProfileRepository>();
        services.AddSingleton<HumanActionRepository>();
        services.AddSingleton<AcceptanceReportRepository>();
        services.TryAddSingleton<MemoryRepository>();
        services.AddSingleton<PublishRunner>();
        services.AddHostedService<PublishWorker>();
        services.AddHostedService<PullRequestWatcher>();
        return services;
    }
}

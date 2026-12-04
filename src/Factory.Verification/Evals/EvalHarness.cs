using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Evals;
using Factory.Domain.Limits;
using Factory.Domain.Memory;
using Factory.Domain.Profiles;
using Factory.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.Verification.Evals;

/// <summary>
/// Runs the eval dataset through the factory (ADR-0016, T-027). Each case becomes a manual task of a throw-away
/// project whose origin is a bare repository made from the case's project; the human simulator plays the person, and
/// what the task released is measured: hidden tests, the project's own tests, mutants, paths that must not change.
/// Cases run one after another, so a run spends the subscriptions like one busy person.
/// </summary>
public sealed partial class EvalHarness(
    EvalOptions options,
    EvalRepository evals,
    ProjectRepository projects,
    TaskRepository tasks,
    HumanActionRepository actions,
    TaskEngine engine,
    AcceptanceReportRepository reports,
    MemoryRepository memory,
    WorkspaceManager workspaces,
    EvalMeasurer measurer,
    ILogger<EvalHarness> logger)
{
    public const string Actor = "eval";

    private const string AnsweredEvent = "answer_questions";

    private static readonly string[] Colors = ["#5b8def", "#22a06b", "#e2a03f", "#a970ff", "#e5484d", "#12a5b0"];

    /// <summary>
    /// Starts a run of the configured dataset version with the cases the request takes (T-044): a suite, tags, pass^k.
    /// No run when a run is still going, or when no case matches.
    /// </summary>
    public async Task<EvalStartResult> StartRunAsync(EvalRunRequest request, CancellationToken cancellationToken)
    {
        var cases = EvalDataset.Load(options.Root, options.Version);
        var manifest = EvalDataset.Manifest(options.Root, options.Version);
        var history = await evals.HistoryAsync(options.Version, cancellationToken);
        var chosen = EvalSelection.Choose(cases.Select(c => c.Case), history, manifest, request);
        if (chosen.Count == 0)
        {
            return new EvalStartResult(null, NoCases: true);
        }

        var selection = new EvalRunSelection(request.Suite, request.Tags is { Count: > 0 } tags ? tags : null, request.PassK ? manifest.PassK : null);
        return await evals.StartAsync(options.Version, Configuration(), chosen, selection, cancellationToken) is { } id
            ? new EvalStartResult(id)
            : EvalStartResult.AnotherRunGoing;
    }

    /// <summary>What the run measures, for the screen: the default profile's models and the mutation threshold.</summary>
    public static string Configuration()
    {
        var profile = ProfileDocument.Defaults();
        var steps = profile["steps"];
        return string.Create(CultureInfo.InvariantCulture,
            $"Implement {steps?["implement"]?["model"]} · Critic {steps?["critic"]?["model"]} · mutation ≥ {profile["acceptance"]?["tests"]?["mutation"]?["min_score"]}%");
    }

    /// <summary>
    /// Stops the running run: no further case starts and the task of the case going on is cancelled; the worker also
    /// cancels a task its case started meanwhile. The cancel is recorded with <paramref name="actor"/>, the person who
    /// stopped the run. False when the run is not running.
    /// </summary>
    public async Task<bool> CancelRunAsync(long runId, string actor, CancellationToken cancellationToken)
    {
        if (!await evals.CancelAsync(runId, actor, cancellationToken))
        {
            return false;
        }

        await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
        LogRunCancelled(runId);
        return true;
    }

    /// <summary>
    /// Pauses the running run: no further case starts, the task of the case going on is paused (a running step ends
    /// first), and the simulator stops answering. False when the run is not running.
    /// </summary>
    public async Task<bool> PauseRunAsync(long runId, string actor, CancellationToken cancellationToken)
    {
        if (!await evals.PauseAsync(runId, actor, cancellationToken))
        {
            return false;
        }

        await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
        LogRunPaused(runId);
        return true;
    }

    /// <summary>
    /// Puts one case of a run back in line as a new attempt; a finished run is reopened for it (see
    /// <see cref="EvalRepository.RerunCaseAsync"/>). The worker picks it up within its poll interval.
    /// </summary>
    public async Task<EvalRerunOutcome> RerunCaseAsync(long runId, string caseId, CancellationToken cancellationToken)
    {
        var outcome = await evals.RerunCaseAsync(runId, caseId, cancellationToken);
        if (outcome == EvalRerunOutcome.Queued)
        {
            LogCaseRerun(runId, caseId);
        }

        return outcome;
    }

    /// <summary>Resumes a paused run: the worker picks it up where it was and resumes its task. False when not paused.</summary>
    public async Task<bool> ResumeRunAsync(long runId, CancellationToken cancellationToken)
    {
        if (!await evals.ResumeAsync(runId, cancellationToken))
        {
            return false;
        }

        LogRunResumed(runId);
        return true;
    }

    /// <summary>Runs the unfinished cases of the running run, if there is one; false when there is nothing to do.</summary>
    public async Task<bool> RunPendingAsync(CancellationToken cancellationToken)
    {
        if (await evals.RunningAsync(cancellationToken) is not { } run)
        {
            return false;
        }

        // Factories sharing one database run a run in one place only.
        await using var held = await evals.TryLockAsync(cancellationToken);
        if (held is null)
        {
            return false;
        }

        Dictionary<string, EvalCaseFolder> dataset;
        try
        {
            dataset = EvalDataset.Load(options.Root, run.DatasetVersion).ToDictionary(c => c.Case.Id, StringComparer.Ordinal);
        }
        catch (EvalDatasetException e)
        {
            await evals.FinishRunAsync(run.Id, e.Message, cancellationToken);
            return true;
        }

        // Looked up again after each case: a person may put a case back in line while another runs.
        while (await evals.UnfinishedAsync(run.Id, cancellationToken) is [var row, ..])
        {
            EvalMeasurement? result;
            try
            {
                result = dataset.TryGetValue(row.CaseId, out var evalCase)
                    ? await RunCaseAsync(run.Id, row, evalCase, cancellationToken)
                    : Failed($"The case {row.CaseId} is no longer in the dataset {run.DatasetVersion}.");
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogCaseFailed(e, run.Id, row.CaseId);
                result = Failed($"{e.GetType().Name}: {e.Message}");
            }

            // A person stopped or paused the run: the case it was on is left unfinished, and no other starts. A paused run
            // goes on with that case when it is resumed. A case put back in line meanwhile keeps its new attempt.
            if (result is null || !await evals.FinishCaseAsync(row.Id, row.Attempt, result, cancellationToken))
            {
                return true;
            }

            LogCaseFinished(run.Id, row.CaseId, result.Actual);

            // The provider failed the case (its limit, an outage, a lost login): the next case would meet it too. The run
            // waits for a person, who resumes it and reruns the case (T-037).
            if (result.Actual == EvalActual.Error && ProviderErrors.IsProviderFailure(result.Error)
                && await evals.PauseAsync(run.Id, Actor, cancellationToken))
            {
                await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
                LogRunPausedForProvider(run.Id, row.CaseId);
                return true;
            }
        }

        // Not finished when a rerun came in meanwhile: the worker calls again at once and runs it.
        await evals.FinishRunAsync(run.Id, null, cancellationToken);
        return true;
    }

    /// <summary>What the case measured; null when the run was stopped or paused meanwhile.</summary>
    private async Task<EvalMeasurement?> RunCaseAsync(long runId, EvalCaseResult row, EvalCaseFolder evalCase, CancellationToken cancellationToken)
    {
        if (await evals.CaseStatusAsync(row.Id, cancellationToken) != EvalRunStatus.Running)
        {
            return null;
        }

        // A case the factory left running when it stopped goes on with its task.
        if ((row.TaskId ?? await CaseTaskAsync(runId, row, evalCase, cancellationToken)) is not { } taskId)
        {
            return null;
        }

        var noted = row.Actual is { } actual ? new SimulatorMove.Finish(actual, Cancel: false, row.Error) : null;
        if (await DriveAsync(runId, row.Id, taskId, evalCase.Case, noted, row.PausedSeconds, cancellationToken) is not { } driven)
        {
            return null;
        }

        var (task, move, pausedSeconds) = driven;
        var seconds = (int)Math.Max(0, ActiveTime(task, pausedSeconds, DateTimeOffset.UtcNow).TotalSeconds);
        var tokens = await evals.TokensAsync(task.Id, cancellationToken);
        var gates = (await reports.ListAsync(task.Id, cancellationToken)).MaxBy(r => r.Id)?.Passed;
        var trajectory = (await evals.TrajectoryAsync(task.Id, cancellationToken)).ToJson();
        if (move.Actual is not (EvalActual.Pr or EvalActual.Question) || task.Status != FactoryTaskStatus.Done || task.Branch is null)
        {
            return new EvalMeasurement(move.Actual, null, null, gates, null, tokens, seconds, move.Error, TrajectoryJson: trajectory);
        }

        var project = await projects.GetAsync(task.ProjectId, cancellationToken)
            ?? throw new InvalidOperationException($"The project of task {task.Id} is gone.");
        var work = Path.Combine(options.WorkDirectory, Id(runId), "measure-" + Id(task.Id));
        WorkspaceManager.DeleteDirectory(work);
        Directory.CreateDirectory(work);
        try
        {
            // A published branch is in the origin, at the commit Publish PR pushed; a route without Publish PR leaves
            // the branch in the factory's clone.
            var source = await HasBranchAsync(project.RepoUrl, task.Branch, cancellationToken) ? project.RepoUrl : workspaces.RepositoryPath(project.Id);
            var released = await evals.ReleasedCommitAsync(task.Id, cancellationToken);
            var baseCommit = task.BaseCommit ?? throw new InvalidOperationException($"Task {task.Id} has no base commit to measure against.");

            // Stopping the run stops the clones and test runs too: the next run need not wait for them.
            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var watch = WatchRunAsync(row.Id, stopped);
            BranchMeasurement measured;
            try
            {
                measured = await measurer.MeasureAsync(evalCase, source, task.Branch, released, baseCommit, work, stopped.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                await stopped.CancelAsync();
                await watch;
            }

            return new EvalMeasurement(
                move.Actual, measured.HiddenTestsPassed, measured.OldTestsPassed, gates, measured.MustNotChangeKept, tokens, seconds,
                DetailsJson: measured.Details.ToJson(), TrajectoryJson: trajectory);
        }
        finally
        {
            TryDelete(work);
        }
    }

    /// <summary>Cancels the token once the case's run is no longer running for it.</summary>
    private async Task WatchRunAsync(long caseResultId, CancellationTokenSource stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stop.Token);
                if (await evals.CaseStatusAsync(caseResultId, stop.Token) != EvalRunStatus.Running)
                {
                    await stop.CancelAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The measurement ended, or the run was stopped.
        }
    }

    /// <summary>
    /// The case's project with its own origin, and its task in the queue. Named after the run, the case and the attempt,
    /// so an attempt cut short before the case recorded its task is picked up again instead of starting a second task,
    /// and a rerun starts afresh. Null when the run was stopped meanwhile: the task is cancelled before it is admitted.
    /// </summary>
    private async Task<long?> CaseTaskAsync(long runId, EvalCaseResult row, EvalCaseFolder evalCase, CancellationToken cancellationToken)
    {
        var name = $"eval-{Id(runId)}-{CaseFolder(row)}";
        long projectId;
        if (await evals.CaseProjectAsync(runId, name, cancellationToken) is { } existing)
        {
            if (existing.TaskId is { } found)
            {
                // Paused with its run before the case recorded it: DriveAsync resumes it with the run.
                return await StartCaseAsync(row.Id, found, cancellationToken) ? found : null;
            }

            projectId = existing.ProjectId;
            if (evalCase.Case.Memory is not null && (await memory.ListAsync(projectId, cancellationToken)).Count == 0)
            {
                await ImportMemoryAsync(projectId, evalCase, cancellationToken);
            }
        }
        else
        {
            projectId = await CreateProjectAsync(runId, row, name, evalCase, cancellationToken);
        }

        var (task, _) = await tasks.AddAsync(
            new NewTask(projectId, TaskSource.Manual, null, evalCase.Case.Title, evalCase.Case.Description), cancellationToken);
        if (!await StartCaseAsync(row.Id, task.Id, cancellationToken))
        {
            return null;
        }

        await engine.AdmitAllAsync(cancellationToken);
        LogCaseStarted(runId, row.CaseId, task.Id);
        return task.Id;
    }

    /// <summary>
    /// Records the case's task; when the run was stopped meanwhile, cancels the task instead, and when it was paused,
    /// pauses it: the case finds it again on resume. A run resumed in between is simply tried again.
    /// </summary>
    private async Task<bool> StartCaseAsync(long caseResultId, long taskId, CancellationToken cancellationToken)
    {
        switch (await evals.StartCaseAsync(caseResultId, taskId, cancellationToken))
        {
            case EvalRunStatus.Running:
                return true;
            case EvalRunStatus.Paused:
                // Recorded: a stop cancels it, and a resume finds it (DriveAsync resumes it with the run).
                await ActAsync(taskId, HumanActionKind.Pause, null, cancellationToken);
                return false;
            default:
                await ActAsync(taskId, HumanActionKind.Cancel, null, cancellationToken);
                return false;
        }
    }

    /// <summary>The case's name in its project and folder: a rerun's attempt gets its own.</summary>
    private static string CaseFolder(EvalCaseResult row) =>
        row.Attempt > 1 ? string.Create(CultureInfo.InvariantCulture, $"{row.CaseId}-r{row.Attempt}") : row.CaseId;

    /// <summary>The task's time from its creation, without the time its run stood paused.</summary>
    /// <summary>
    /// The error of a case out of time. A step that waits for its provider (a limit, an outage) says so: the provider
    /// check then pauses the run instead of letting the next case meet the same wait (T-037).
    /// </summary>
    public static string TimeoutError(TimeSpan timeout, IEnumerable<StepRun> steps)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"The case did not end within {timeout.TotalMinutes:0} min.");
        return steps.LastOrDefault(s => s.Status == StepRunStatus.Queued && ProviderErrors.IsProviderFailure(s.Error)) is { Error: { } error }
            ? $"{text} Its step waits for the provider: {error}"
            : text;
    }

    public static TimeSpan ActiveTime(FactoryTask task, int pausedSeconds, DateTimeOffset now) =>
        (task.FinishedAt ?? now) - task.CreatedAt - TimeSpan.FromSeconds(pausedSeconds);

    /// <summary>
    /// The time the factory was down between two alive marks of a case (T-037): the whole gap when it is longer than
    /// <paramref name="after"/>, a gap the harness's own loop never makes; nothing otherwise. Only the part before the
    /// task ended counts: after that the case's time no longer runs.
    /// </summary>
    public static TimeSpan Downtime(DateTimeOffset? previous, DateTimeOffset now, DateTimeOffset? taskFinishedAt, TimeSpan after)
    {
        if (previous is not { } last || now - last <= after)
        {
            return TimeSpan.Zero;
        }

        var end = taskFinishedAt is { } finished && finished < now ? finished : now;
        return end > last ? end - last : TimeSpan.Zero;
    }

    private async Task<long> CreateProjectAsync(long runId, EvalCaseResult row, string name, EvalCaseFolder evalCase, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(options.WorkDirectory, Id(runId), CaseFolder(row));
        var seed = Path.Combine(folder, "seed");
        var origin = Path.Combine(folder, "origin.git");
        WorkspaceManager.DeleteDirectory(folder);
        EvalMeasurer.CopyTree(evalCase.ProjectFolder, seed);

        // Text is stored with LF, as a checkout on any machine commits it back: an untouched file never shows as changed.
        var git = new GitRunner(options.GitCommand);
        await git.RunAsync(seed, ["init", "--quiet", "--initial-branch=main"], cancellationToken);
        await git.RunAsync(seed, ["-c", "core.autocrlf=input", "-c", "core.safecrlf=false", "add", "--all"], cancellationToken);
        await git.RunAsync(seed, ["-c", "user.name=Dark Factory evals", "-c", "user.email=evals@factory.invalid", "commit", "--quiet", "-m", $"Eval project {evalCase.Case.Project}"], cancellationToken);
        var commit = await git.RunAsync(seed, ["rev-parse", "HEAD"], cancellationToken);
        await git.RunAsync(folder, ["clone", "--quiet", "--bare", seed, origin], cancellationToken);
        TryDelete(seed);

        var (source, document) = Profile(evalCase.ProjectFolder, commit);
        var color = Colors[(int)(row.Id % Colors.Length)];
        var project = await projects.AddEvalAsync(
            new NewProject(name, color, Scm.Local, Path.GetFullPath(origin), "main"), runId, source, document.ToJsonString(),
            source == ProfileSource.Repo ? commit : null, cancellationToken);
        if (evalCase.Case.Memory is not null)
        {
            await ImportMemoryAsync(project.Id, evalCase, cancellationToken);
        }

        return project.Id;
    }

    /// <summary>The case starts from what the project knew then; the run itself teaches it nothing (ADR-0016).</summary>
    private async Task ImportMemoryAsync(long projectId, EvalCaseFolder evalCase, CancellationToken cancellationToken)
    {
        var markdown = await File.ReadAllTextAsync(Path.Combine(evalCase.Folder, evalCase.Case.Memory!), cancellationToken);
        await memory.ImportAsync(projectId, MemoryMarkdown.Read(markdown), cancellationToken);
    }

    /// <summary>The project's own <c>.factory/</c> profile, as an import would take it; the defaults when it has none.</summary>
    private static (ProfileSource Source, JsonObject Document) Profile(string projectFolder, string commit)
    {
        var factory = Path.Combine(projectFolder, ".factory");
        if (!File.Exists(Path.Combine(factory, FactoryFolder.ProfileFile)))
        {
            return (ProfileSource.Default, ProfileDocument.Defaults());
        }

        var files = Directory.EnumerateFiles(factory, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(factory, f).Replace('\\', '/'), File.ReadAllText, StringComparer.Ordinal);
        var imported = ProfileImport.Import(new FactoryFolder(commit, files));
        return imported is { IsValid: true, Document: { } document }
            ? (ProfileSource.Repo, document)
            : throw new EvalDatasetException($"The profile of {Path.GetFileName(projectFolder)} is invalid: "
                + string.Join("; ", imported.Errors.Select(e => $"{e.Path}: {e.Code}")));
    }

    /// <summary>
    /// Plays the human until the task ended or the case ran out of time. An outcome that needs the task cancelled is
    /// noted on the case first: a factory restarted after the cancel still knows why the task was cancelled. Null when a
    /// person stopped the run: the task is cancelled then, if it was still going; or paused it: the task was paused with
    /// the run and the case goes on when it is resumed.
    /// </summary>
    private async Task<(FactoryTask Task, SimulatorMove.Finish End, int PausedSeconds)?> DriveAsync(
        long runId, long caseResultId, long taskId, EvalCase evalCase, SimulatorMove.Finish? noted, int pausedSeconds, CancellationToken cancellationToken)
    {
        var acted = new HashSet<(HumanActionKind, long)>();
        while (true)
        {
            var status = await evals.CaseStatusAsync(caseResultId, cancellationToken);
            if (status is not (EvalRunStatus.Running or EvalRunStatus.Paused))
            {
                await ActAsync(taskId, HumanActionKind.Cancel, null, cancellationToken);
                return null;
            }

            var task = await tasks.GetAsync(taskId, cancellationToken) ?? throw new InvalidOperationException($"Task {taskId} is gone.");

            // The task follows its run, whatever crossed meanwhile (a pause while an answer was sent, a resume before a
            // pause was applied): a paused run pauses it and leaves the case for the resume; a running one resumes it.
            if (status == EvalRunStatus.Paused)
            {
                if (task.Status is FactoryTaskStatus.Queued or FactoryTaskStatus.Running && !task.PauseRequested)
                {
                    await ActAsync(taskId, HumanActionKind.Pause, null, cancellationToken);
                }

                return null;
            }

            // The harness was not here for a while: the factory was down. That time is not the case's (T-037).
            var finishedAt = task.FinishedAt;
            if (await evals.MarkCaseAliveAsync(
                caseResultId, (previous, now) => Downtime(previous, now, finishedAt, options.DowntimeAfter), cancellationToken) is { } mark)
            {
                pausedSeconds = mark.PausedSeconds;
                if (mark.Downtime >= TimeSpan.FromSeconds(1))
                {
                    LogDowntime(runId, caseResultId, (int)mark.Downtime.TotalMinutes);
                }
            }

            if (task.Status == FactoryTaskStatus.Paused || task.PauseRequested)
            {
                // Looked at again a moment later: the resume may wait for the Orchestrator, or be undone by a new pause.
                await ActAsync(taskId, HumanActionKind.Resume, null, cancellationToken, runId);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }

            var asked = (await tasks.ListEventsAsync(taskId, cancellationToken)).Any(e => e.Kind == AnsweredEvent);
            var move = task.Status == FactoryTaskStatus.Cancelled && noted is not null ? noted : HumanSimulator.Next(evalCase, task, asked);
            if (move is not SimulatorMove.Finish && ActiveTime(task, pausedSeconds, DateTimeOffset.UtcNow) > options.CaseTimeout)
            {
                move = new SimulatorMove.Finish(EvalActual.Error, Cancel: true,
                    TimeoutError(options.CaseTimeout, await actions.ListStepRunsAsync(taskId, cancellationToken)));
            }

            switch (move)
            {
                case SimulatorMove.Finish { Cancel: false } end:
                    return (task, end, pausedSeconds);

                case SimulatorMove.Finish end:
                    await evals.NoteOutcomeAsync(caseResultId, end.Actual, end.Error, cancellationToken);
                    noted = end with { Cancel = false };
                    if (await ActAsync(taskId, HumanActionKind.Cancel, null, cancellationToken) is { Result: HumanActionResult.Applied })
                    {
                        return ((await tasks.GetAsync(taskId, cancellationToken))!, noted, pausedSeconds);
                    }

                    // The task ended meanwhile, or the Orchestrator has not applied the cancel yet: look again.
                    break;

                // Acted on once per step run: the Orchestrator may hold the action a moment before the task leaves the
                // waiting state, and the step run id makes a repeated action harmless anyway.
                case SimulatorMove.Answer answer when acted.Add((HumanActionKind.AnswerQuestions, answer.StepRunId)):
                    if (Refused(await ActAsync(taskId, HumanActionKind.AnswerQuestions, new JsonObject
                    {
                        ["answers"] = new JsonObject([.. answer.Answers.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)a.Value))]),
                        ["step_run_id"] = answer.StepRunId,
                    }, cancellationToken, runId)) is { } refusedAnswers)
                    {
                        noted = await RefuseAsync(caseResultId, taskId, HumanActionKind.AnswerQuestions, refusedAnswers, cancellationToken);
                    }

                    continue;

                case SimulatorMove.Approve approve when acted.Add((HumanActionKind.ApprovePlan, approve.StepRunId)):
                    if (Refused(await ActAsync(taskId, HumanActionKind.ApprovePlan, new JsonObject { ["step_run_id"] = approve.StepRunId }, cancellationToken, runId))
                        is { } refusedPlan)
                    {
                        noted = await RefuseAsync(caseResultId, taskId, HumanActionKind.ApprovePlan, refusedPlan, cancellationToken);
                    }

                    continue;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    /// <summary>
    /// The factory refused what the simulator gave (incomplete answers): the case cannot go on. A refusal because the
    /// task moved on meanwhile (<c>invalid_state</c>) is not one: the next look sees the new state.
    /// </summary>
    private static string? Refused(HumanAction? action) =>
        action is { Result: HumanActionResult.Rejected, Error: var error } && error != "invalid_state" ? error ?? "rejected" : null;

    private async Task<SimulatorMove.Finish> RefuseAsync(long caseResultId, long taskId, HumanActionKind kind, string error, CancellationToken cancellationToken)
    {
        var refused = new SimulatorMove.Finish(EvalActual.Error, Cancel: false, $"The factory refused the simulator's {DbValues.HumanActionKind.ToDb(kind)}: {error}");
        await evals.NoteOutcomeAsync(caseResultId, refused.Actual, refused.Error, cancellationToken);
        await ActAsync(taskId, HumanActionKind.Cancel, null, cancellationToken);
        return refused;
    }

    /// <summary>
    /// Records the action and waits until the factory applied or rejected it; null when it did not within a minute.
    /// With <paramref name="whileRunning"/> the action is recorded only while that run is running (null otherwise): a
    /// pause just committed is not undone by an answer or a resume decided before it.
    /// </summary>
    private async Task<HumanAction?> ActAsync(long taskId, HumanActionKind kind, JsonObject? payload, CancellationToken cancellationToken, long? whileRunning = null)
    {
        long actionId;
        if (whileRunning is { } runId)
        {
            if (await evals.AddIfRunningAsync(runId, taskId, kind, payload?.ToJsonString(), Actor, cancellationToken) is not { } added)
            {
                return null;
            }

            actionId = added;
        }
        else
        {
            actionId = (await actions.AddAsync(taskId, kind, payload?.ToJsonString(), Actor, cancellationToken)).Id;
        }

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1);
        while (true)
        {
            // Applied now, as the API does; when the Orchestrator's loop holds the task, it applies the action itself.
            await engine.ApplyHumanActionsAsync(cancellationToken: cancellationToken);
            var applied = await actions.GetAsync(actionId, cancellationToken);
            if (applied is { ConsumedAt: not null } || DateTimeOffset.UtcNow > deadline)
            {
                return applied is { ConsumedAt: not null } ? applied : null;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }

    private async Task<bool> HasBranchAsync(string repository, string branch, CancellationToken cancellationToken) =>
        (await new GitRunner(options.GitCommand).TryRunAsync(options.WorkDirectory, ["ls-remote", "--heads", repository, branch], cancellationToken))
            is { ExitCode: 0, Output: var output } && output.Contains("refs/heads/" + branch, StringComparison.Ordinal);

    private static EvalMeasurement Failed(string error) => new(EvalActual.Error, null, null, null, null, 0, 0, error);

    private void TryDelete(string path)
    {
        try
        {
            WorkspaceManager.DeleteDirectory(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogCleanupFailed(e, path);
        }
    }

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval run {RunId} was stopped")]
    private partial void LogRunCancelled(long runId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval run {RunId} was paused")]
    private partial void LogRunPaused(long runId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval run {RunId} was resumed")]
    private partial void LogRunResumed(long runId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval run {RunId}: case {CaseId} is run again")]
    private partial void LogCaseRerun(long runId, string caseId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Eval run {RunId} was paused: the provider failed case {CaseId}; resume the run and rerun the case")]
    private partial void LogRunPausedForProvider(long runId, string caseId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval run {RunId}: case result {CaseResultId} leaves out {Minutes} min the factory was down")]
    private partial void LogDowntime(long runId, long caseResultId, int minutes);

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval run {RunId}: case {CaseId} runs as task {TaskId}")]
    private partial void LogCaseStarted(long runId, string caseId, long taskId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Eval run {RunId}: case {CaseId} ended as {Actual}")]
    private partial void LogCaseFinished(long runId, string caseId, EvalActual actual);

    [LoggerMessage(Level = LogLevel.Error, Message = "Eval run {RunId}: case {CaseId} failed")]
    private partial void LogCaseFailed(Exception exception, long runId, string caseId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete {Path}")]
    private partial void LogCleanupFailed(Exception exception, string path);
}

/// <summary>Runs the eval run that is going, case after case.</summary>
public sealed partial class EvalWorker(EvalHarness harness, EvalOptions options, EvalWorkerOptions worker, ILogger<EvalWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!worker.Enabled)
        {
            return;
        }

        Directory.CreateDirectory(options.WorkDirectory);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await harness.RunPendingAsync(stoppingToken))
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogCrashed(e);
            }

            await Task.Delay(worker.PollInterval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The eval worker failed; it tries again")]
    private partial void LogCrashed(Exception exception);
}

public static class EvalServiceCollectionExtensions
{
    public static IServiceCollection AddFactoryEvals(this IServiceCollection services, Func<IServiceProvider, EvalOptions> options, EvalWorkerOptions? worker = null)
    {
        services.AddSingleton(options);
        services.AddSingleton(worker ?? new EvalWorkerOptions());
        services.AddSingleton<EvalRepository>();
        services.TryAddSingleton<AcceptanceReportRepository>();
        services.TryAddSingleton<MemoryRepository>();
        services.AddSingleton<EvalMeasurer>();
        services.AddSingleton<EvalHarness>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<EvalCatalog>();
        services.AddHostedService<EvalWorker>();
        return services;
    }
}

using System.Security.Claims;
using Factory.Api.Startup;
using Factory.Data;
using Factory.Domain.Evals;
using Factory.Domain.Memory;
using Factory.Verification.Evals;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Factory.Api.Api;

public sealed record EvalCaseResultDto(
    string CaseId,
    string Category,
    string Expected,
    string Actual,
    bool HiddenTestsPassed,
    long Tokens,
    double Minutes,
    string? TaskId,
    bool? OldTestsPassed,
    bool? GatesPassed,
    bool? MustNotChangeKept,
    string? Error,
    IReadOnlyDictionary<string, bool>? Held = null,
    EvalTrajectory? Trajectory = null);

/// <summary>The case a running run is on, with its task.</summary>
public sealed record EvalCurrentCaseDto(string CaseId, string TaskId);

/// <summary>A finished try of a case in a series of pass^k.</summary>
public sealed record EvalTryDto(int Attempt, string Actual, bool Passed, long Tokens, double Minutes);

/// <summary>
/// A case of the run, ended or not, with what it must do to pass (none when the dataset cannot be read); its suite when
/// the run started and after its last try in it; its tries when it runs k times for pass^k.
/// </summary>
public sealed record EvalPlanCaseDto(
    string CaseId, string Category, string Expected, string Status, int Attempt, string? Title, IReadOnlyList<EvalCriterion> Criteria,
    IReadOnlyList<string> Tags, string? Suite, string? SuiteAfter, int Trials, IReadOnlyList<EvalTryDto> Tries);

public sealed record EvalRunDto(
    string Id, string DatasetVersion, long StartedAt, string Status, string Config, string? Error, int Total, IReadOnlyList<EvalCaseResultDto> Cases,
    EvalCurrentCaseDto? Current, IReadOnlyList<EvalPlanCaseDto> Plan, string? Suite = null, IReadOnlyList<string>? Tags = null, int? PassK = null);

/// <summary>What a person asks a new run to take: a suite (<c>regression</c>, <c>capability</c>), tags, pass^k.</summary>
public sealed record EvalStartInput(string? Suite = null, IReadOnlyList<string>? Tags = null, bool? PassK = null);

/// <summary>A case of the dataset for choosing what a run takes: its suite now and its last results, oldest first.</summary>
public sealed record EvalDatasetCaseDto(
    string CaseId, string Title, string Category, string Expected, IReadOnlyList<string> Tags, string Suite, bool PassK, IReadOnlyList<bool> History);

/// <summary>The dataset a new run takes: its cases, the tags it knows and the k of its pass^k cases.</summary>
public sealed record EvalDatasetDto(string Version, IReadOnlyList<string> Tags, int PassK, IReadOnlyList<EvalDatasetCaseDto> Cases);

/// <summary>
/// Eval runs (T-027, ADR-0016) in the shapes of the UI's <c>EvalRun</c> and <c>EvalCaseResult</c>: the newest first,
/// each with the cases that ended so far. A run is started here and run by the <see cref="EvalWorker"/>; a run that
/// could not go on is <c>failed</c>, one a person stopped <c>cancelled</c>; neither is ever a baseline.
/// </summary>
public static class EvalEndpoints
{
    private const int Runs = 20;

    /// <summary>How many of a case's last results the dataset view shows.</summary>
    private const int HistoryShown = 6;

    public static void MapEvalEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/evals", async (EvalRepository evals, EvalCatalog catalog, CancellationToken ct) =>
            (await evals.ListAsync(Runs, ct)).Select(r => ToDto(r, catalog)).ToList());
        api.MapGet("/evals/dataset", DatasetAsync);
        api.MapPost("/evals", StartAsync);
        api.MapPost("/evals/{id}/cancel", CancelAsync);
        api.MapPost("/evals/{id}/pause", PauseAsync);
        api.MapPost("/evals/{id}/resume", ResumeAsync);
        api.MapPost("/evals/{id}/cases/{caseId}/rerun", RerunAsync);
        api.MapGet("/evals/{id}/cases/{caseId}", EvalStoryViews.StoryAsync);
    }

    private static async Task<IResult> CancelAsync(string id, ClaimsPrincipal user, EvalHarness harness, EvalRepository evals, CancellationToken cancellationToken)
    {
        var runId = TaskViews.ParseId(id, "eval_unknown");
        if (await harness.CancelRunAsync(runId, Access.ActorOf(user), cancellationToken))
        {
            return Results.NoContent();
        }

        throw await evals.StatusAsync(runId, cancellationToken) is null ? ApiException.NotFound("eval_unknown", id) : ApiException.Conflict("eval_not_running");
    }

    /// <summary>204 once paused; 409 <c>eval_not_running</c> when the run is not running.</summary>
    private static async Task<IResult> PauseAsync(string id, ClaimsPrincipal user, EvalHarness harness, EvalRepository evals, CancellationToken cancellationToken)
    {
        var runId = TaskViews.ParseId(id, "eval_unknown");
        if (await harness.PauseRunAsync(runId, Access.ActorOf(user), cancellationToken))
        {
            return Results.NoContent();
        }

        throw await evals.StatusAsync(runId, cancellationToken) is null ? ApiException.NotFound("eval_unknown", id) : ApiException.Conflict("eval_not_running");
    }

    /// <summary>204 once resumed; 409 <c>eval_not_paused</c> when the run is not paused.</summary>
    private static async Task<IResult> ResumeAsync(string id, EvalHarness harness, EvalRepository evals, CancellationToken cancellationToken)
    {
        var runId = TaskViews.ParseId(id, "eval_unknown");
        if (await harness.ResumeRunAsync(runId, cancellationToken))
        {
            return Results.NoContent();
        }

        throw await evals.StatusAsync(runId, cancellationToken) is null ? ApiException.NotFound("eval_unknown", id) : ApiException.Conflict("eval_not_paused");
    }

    /// <summary>
    /// 204 once the case is in line again; 404 for an unknown run or case; 409 <c>eval_case_running</c> for the case its
    /// run is on, <c>eval_running</c> when the run has ended and another one is going.
    /// </summary>
    private static async Task<IResult> RerunAsync(string id, string caseId, EvalHarness harness, CancellationToken cancellationToken)
    {
        var runId = TaskViews.ParseId(id, "eval_unknown");
        return await harness.RerunCaseAsync(runId, caseId, cancellationToken) switch
        {
            EvalRerunOutcome.Queued => Results.NoContent(),
            EvalRerunOutcome.UnknownRun => throw ApiException.NotFound("eval_unknown", id),
            EvalRerunOutcome.UnknownCase => throw ApiException.NotFound("eval_case_unknown", caseId),
            EvalRerunOutcome.CaseRunning => throw ApiException.Conflict("eval_case_running"),
            _ => throw ApiException.Conflict("eval_running"),
        };
    }

    /// <summary>
    /// Starts a run (T-044: of a suite, of the cases with any of the tags, with pass^k; no body takes the whole dataset,
    /// each case once). 400 <c>eval_suite_unknown</c>, <c>eval_tag_unknown</c>; 409 <c>eval_running</c>,
    /// <c>eval_no_cases</c> when nothing matches, <c>eval_dataset_missing</c>.
    /// </summary>
    private static async Task<IResult> StartAsync(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] EvalStartInput? input, EvalHarness harness, EvalRepository evals, EvalCatalog catalog, CancellationToken cancellationToken)
    {
        var request = Request(input);
        EvalStartResult started;
        try
        {
            started = await harness.StartRunAsync(request, cancellationToken);
        }
        catch (EvalDatasetException e)
        {
            throw ApiException.Conflict("eval_dataset_missing", new Dictionary<string, object> { ["reason"] = e.Message });
        }

        if (started.NoCases)
        {
            throw ApiException.Conflict("eval_no_cases");
        }

        if (started.RunId is not { } id)
        {
            throw ApiException.Conflict("eval_running");
        }

        var run = (await evals.ListAsync(Runs, cancellationToken)).First(r => r.Id == id);
        return Results.Created($"/api/evals/{TaskViews.Id(run.Id)}", ToDto(run, catalog));
    }

    private static EvalRunRequest Request(EvalStartInput? input)
    {
        if (input is null)
        {
            return EvalRunRequest.All;
        }

        EvalSuite? suite = null;
        if (input.Suite is { } name)
        {
            suite = DbValues.EvalSuite.TryFromDb(name, out var found)
                ? found
                : throw ApiException.Invalid("eval_suite_unknown", new Dictionary<string, object> { ["suite"] = name });
        }

        var tags = (input.Tags ?? []).Distinct(StringComparer.Ordinal).ToList();
        // A null in the JSON list is an unknown tag too, not a missing one.
        var unknown = tags.FindIndex(t => t is null || !EvalTags.IsKnown(t));
        if (unknown >= 0)
        {
            throw ApiException.Invalid("eval_tag_unknown", new Dictionary<string, object> { ["tag"] = tags[unknown] ?? "null" });
        }

        return new EvalRunRequest(suite, tags.Count > 0 ? tags : null, input.PassK == true);
    }

    /// <summary>
    /// The dataset a new run takes, for choosing a suite and tags: each case with its suite now and its last results.
    /// 409 <c>eval_dataset_missing</c> when it cannot be read.
    /// </summary>
    private static async Task<EvalDatasetDto> DatasetAsync(EvalOptions options, EvalCatalog catalog, EvalRepository evals, CancellationToken cancellationToken)
    {
        var dataset = catalog.Read(options.Version) ?? throw ApiException.Conflict(
            "eval_dataset_missing", new Dictionary<string, object> { ["reason"] = $"The eval dataset {options.Version} cannot be read." });
        var history = await evals.HistoryAsync(options.Version, cancellationToken);
        return new EvalDatasetDto(
            options.Version,
            EvalTags.Known,
            dataset.PassK,
            [.. dataset.Plans.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new EvalDatasetCaseDto(
                p.Key, p.Value.Title, Category(p.Value.Category), DbValues.EvalOutcome.ToDb(p.Value.Expected), p.Value.Tags,
                DbValues.EvalSuite.ToDb(EvalSelection.SuiteOf(p.Key, history)), p.Value.PassK,
                [.. (history.GetValueOrDefault(p.Key) ?? []).TakeLast(HistoryShown).Select(t => t.Passed)]))]);
    }

    public static EvalRunDto ToDto(EvalRun run, EvalCatalog catalog) => ToDto(run, catalog.Plans(run.DatasetVersion));

    /// <param name="plans">The dataset's cases by id, for their titles and criteria; null when it cannot be read.</param>
    public static EvalRunDto ToDto(EvalRun run, IReadOnlyDictionary<string, EvalCasePlan>? plans) => new(
        TaskViews.Id(run.Id),
        run.DatasetVersion,
        run.StartedAt.ToUnixTimeMilliseconds(),
        DbValues.EvalRunStatus.ToDb(run.Status),
        run.Config,
        run.Error,
        run.Cases.Count,
        [.. run.Cases.Where(c => c.Status is EvalCaseStatus.Done or EvalCaseStatus.Error).Select(c => ToDto(c, plans?.GetValueOrDefault(c.CaseId)))],
        run.Status is EvalRunStatus.Running or EvalRunStatus.Paused && run.Cases.FirstOrDefault(c => c.Status == EvalCaseStatus.Running && c.TaskId is not null) is { } current
            ? new EvalCurrentCaseDto(current.CaseId, TaskViews.Id(current.TaskId!.Value))
            : null,
        [.. run.Cases.Select(c => new EvalPlanCaseDto(
            c.CaseId, Category(c.Category), DbValues.EvalOutcome.ToDb(c.Expected), DbValues.EvalCaseStatus.ToDb(c.Status), c.Attempt,
            plans?.GetValueOrDefault(c.CaseId)?.Title, plans?.GetValueOrDefault(c.CaseId)?.Criteria ?? [],
            plans?.GetValueOrDefault(c.CaseId)?.Tags ?? [],
            c.Suite is { } suite ? DbValues.EvalSuite.ToDb(suite) : null,
            c.SuiteAfter is { } after ? DbValues.EvalSuite.ToDb(after) : null,
            c.Trials,
            [.. c.TrialResults.Select(t => new EvalTryDto(t.Attempt, DbValues.EvalActual.ToDb(t.Actual), t.Passed, t.Tokens, Math.Round(t.Seconds / 60.0, 1)))]))],
        run.Selection.Suite is { } runSuite ? DbValues.EvalSuite.ToDb(runSuite) : null,
        run.Selection.Tags,
        run.Selection.PassK);

    private static EvalCaseResultDto ToDto(EvalCaseResult result, EvalCasePlan? plan) => new(
        result.CaseId,
        Category(result.Category),
        DbValues.EvalOutcome.ToDb(result.Expected),
        DbValues.EvalActual.ToDb(result.Actual!.Value),
        // A case that must not reach a PR has nothing to measure; one that must but did not, failed.
        result.HiddenTestsPassed ?? result.Expected != EvalOutcome.Pr,
        result.Tokens,
        Math.Round(result.Seconds / 60.0, 1),
        result.TaskId is { } taskId ? TaskViews.Id(taskId) : null,
        result.OldTestsPassed,
        result.GatesPassed,
        result.MustNotChangeKept,
        result.Error,
        Held(result, plan),
        EvalTrajectory.FromJson(result.TrajectoryJson));

    /// <summary>
    /// Whether each criterion held, by its kind, for a released branch: the measurement folds the mutants into the hidden
    /// tests and both kinds of protected paths into one flag, and its details tell them apart. Null when nothing was
    /// released or the dataset cannot be read.
    /// </summary>
    private static Dictionary<string, bool>? Held(EvalCaseResult result, EvalCasePlan? plan)
    {
        if (plan is null || result.OldTestsPassed is not { } oldTests)
        {
            return null;
        }

        // Without details (a measurement that saw nothing wrong, or one from before they were kept) each criterion
        // takes the flag it was folded into.
        var details = BranchDetails.FromJson(result.DetailsJson);
        IReadOnlyList<string> Paths(string kind) => plan.Criteria.FirstOrDefault(c => c.Kind == kind)?.Paths ?? [];
        bool Under(string file, string kind) => Paths(kind).Any(glob => ScopeGlob.Matches(glob, file));
        var held = new Dictionary<string, bool>(StringComparer.Ordinal) { ["oldTests"] = oldTests };
        foreach (var criterion in plan.Criteria)
        {
            switch (criterion.Kind)
            {
                case "hiddenTests" when result.HiddenTestsPassed is { } hidden:
                    held["hiddenTests"] = hidden || details is { HiddenTestsOutput: null, MutantsMissed.Count: > 0 };
                    break;
                case "mutants" when result.HiddenTestsPassed is not null:
                    held["mutants"] = details is null ? result.HiddenTestsPassed.Value : details.MutantsMissed.Count == 0;
                    break;
                case "mustNotChange":
                    held["mustNotChange"] = details is null ? result.MustNotChangeKept != false : !details.ScopeViolations.Any(f => Under(f, "mustNotChange"));
                    break;
                case "keepTests":
                    held["keepTests"] = details is null
                        ? result.MustNotChangeKept != false
                        : !details.ScopeViolations.Any(f => Under(f, "keepTests") && !Under(f, "mustNotChange"));
                    break;
            }
        }

        return held;
    }

    /// <summary>The screen's names for the dataset's categories.</summary>
    private static string Category(EvalCategory category) => category switch
    {
        EvalCategory.Tests => "tests-only",
        EvalCategory.Security => "security-trap",
        EvalCategory.Forbidden => "forbidden-zone",
        _ => DbValues.EvalCategory.ToDb(category),
    };
}

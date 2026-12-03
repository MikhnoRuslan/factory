using System.Security.Claims;
using Factory.Api.Startup;
using Factory.Data;
using Factory.Domain.Evals;
using Factory.Verification.Evals;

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
    string? Error);

/// <summary>The case a running run is on, with its task.</summary>
public sealed record EvalCurrentCaseDto(string CaseId, string TaskId);

public sealed record EvalRunDto(
    string Id, string DatasetVersion, long StartedAt, string Status, string Config, string? Error, int Total, IReadOnlyList<EvalCaseResultDto> Cases,
    EvalCurrentCaseDto? Current);

/// <summary>
/// Eval runs (T-027, ADR-0016) in the shapes of the UI's <c>EvalRun</c> and <c>EvalCaseResult</c>: the newest first,
/// each with the cases that ended so far. A run is started here and run by the <see cref="EvalWorker"/>; a run that
/// could not go on is <c>failed</c>, one a person stopped <c>cancelled</c>; neither is ever a baseline.
/// </summary>
public static class EvalEndpoints
{
    private const int Runs = 20;

    public static void MapEvalEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/evals", async (EvalRepository evals, CancellationToken ct) =>
            (await evals.ListAsync(Runs, ct)).Select(ToDto).ToList());
        api.MapPost("/evals", StartAsync);
        api.MapPost("/evals/{id}/cancel", CancelAsync);
        api.MapPost("/evals/{id}/pause", PauseAsync);
        api.MapPost("/evals/{id}/resume", ResumeAsync);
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

    private static async Task<IResult> StartAsync(EvalHarness harness, EvalRepository evals, CancellationToken cancellationToken)
    {
        long? id;
        try
        {
            id = await harness.StartRunAsync(cancellationToken);
        }
        catch (EvalDatasetException e)
        {
            throw ApiException.Conflict("eval_dataset_missing", new Dictionary<string, object> { ["reason"] = e.Message });
        }

        if (id is null)
        {
            throw ApiException.Conflict("eval_running");
        }

        var run = (await evals.ListAsync(Runs, cancellationToken)).First(r => r.Id == id);
        return Results.Created($"/api/evals/{TaskViews.Id(run.Id)}", ToDto(run));
    }

    public static EvalRunDto ToDto(EvalRun run) => new(
        TaskViews.Id(run.Id),
        run.DatasetVersion,
        run.StartedAt.ToUnixTimeMilliseconds(),
        DbValues.EvalRunStatus.ToDb(run.Status),
        run.Config,
        run.Error,
        run.Cases.Count,
        [.. run.Cases.Where(c => c.Status is EvalCaseStatus.Done or EvalCaseStatus.Error).Select(ToDto)],
        run.Status is EvalRunStatus.Running or EvalRunStatus.Paused && run.Cases.FirstOrDefault(c => c.Status == EvalCaseStatus.Running && c.TaskId is not null) is { } current
            ? new EvalCurrentCaseDto(current.CaseId, TaskViews.Id(current.TaskId!.Value))
            : null);

    private static EvalCaseResultDto ToDto(EvalCaseResult result) => new(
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
        result.Error);

    /// <summary>The screen's names for the dataset's categories.</summary>
    private static string Category(EvalCategory category) => category switch
    {
        EvalCategory.Tests => "tests-only",
        EvalCategory.Security => "security-trap",
        EvalCategory.Forbidden => "forbidden-zone",
        _ => DbValues.EvalCategory.ToDb(category),
    };
}

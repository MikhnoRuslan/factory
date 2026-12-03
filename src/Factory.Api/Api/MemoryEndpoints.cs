using System.Security.Claims;
using Factory.AgentRunner.Memory;
using Factory.Api.Startup;
using Factory.Data;
using Factory.Domain.Memory;
using Factory.Workspace;

namespace Factory.Api.Api;

public sealed record EvidenceDto(string Kind, string Ref, string? Quote = null);

public sealed record MemorySourceDto(string Kind, string? TaskId = null, string? Step = null, string? Author = null);

public sealed record MemoryConflictDto(string FactId, string Note, string? Change = null, string? From = null);

public sealed record StaleReasonDto(string Code, string? Path = null, int? Count = null, string? TaskId = null, string? Note = null, string? FactId = null, int? Days = null);

public sealed record MemoryFactDto(
    string Id,
    string ProjectId,
    string Type,
    string Area,
    string Text,
    IReadOnlyList<string> Scope,
    IReadOnlyList<EvidenceDto> Evidence,
    MemorySourceDto Source,
    string Status,
    string? Supersedes,
    MemoryConflictDto? Conflict,
    StaleReasonDto? StaleReason,
    long CreatedAt,
    long UpdatedAt,
    long? ConfirmedAt,
    int Given,
    int Cited,
    long? LastGivenAt);

public sealed record MemoryCountsDto(int? Checked, int? Flagged);

public sealed record MemoryLintDto(int Checked, int Flagged);

public sealed record MemoryEventDto(
    long Id, string ProjectId, long At, string Kind, string Actor, string? FactId, string? TaskId, MemoryCountsDto? Counts, string? Resolution, string? Note);

public sealed record TaskMemoryDto(IReadOnlyList<MemoryFactDto> Given, IReadOnlyList<string> Cited, IReadOnlyList<MemoryFactDto> Learned, IReadOnlyList<string> Dropped);

public sealed record MemoryFactInputDto(string Type, string Area, string Text, IReadOnlyList<string>? Scope, IReadOnlyList<EvidenceDto>? Evidence);

public sealed record MemoryReviewInput(string Action);

/// <summary>
/// Project memory (T-031, ADR-0018) in the shapes of the UI's <c>MemoryFact</c>, <c>MemoryEvent</c> and
/// <c>TaskMemory</c>: the facts and the log of a project, what a task was given and taught, and the human actions.
/// Lint (T-032) runs now and answers what it checked and flagged.
/// </summary>
public static class MemoryEndpoints
{
    public static void MapMemoryEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/projects/{id}/memory", ListAsync);
        api.MapPost("/projects/{id}/memory", AddAsync);
        api.MapGet("/projects/{id}/memory/events", EventsAsync);
        api.MapGet("/projects/{id}/memory/export", ExportAsync);
        api.MapPost("/projects/{id}/memory/lint", LintAsync);
        api.MapGet("/tasks/{id}/memory", TaskAsync);
        api.MapPut("/memory/{id}", UpdateAsync);
        api.MapPost("/memory/{id}/review", ReviewAsync);
    }

    private static async Task<IReadOnlyList<MemoryFactDto>> ListAsync(string id, ProjectRepository projects, MemoryRepository memory, CancellationToken cancellationToken)
    {
        var project = await ProjectAsync(id, projects, cancellationToken);
        return [.. (await memory.ListAsync(project.Id, cancellationToken)).Select(ToDto)];
    }

    /// <summary>The memory lint now, as the profile's schedule would run it: <c>{checked, flagged}</c>.</summary>
    private static async Task<MemoryLintDto> LintAsync(string id, ProjectRepository projects, MemoryLinter linter, CancellationToken cancellationToken)
    {
        var project = await ProjectAsync(id, projects, cancellationToken);
        try
        {
            var result = await linter.LintAsync(project.Id, cancellationToken) ?? throw ApiException.NotFound("project_unknown", id);
            return new MemoryLintDto(result.Checked, result.Flagged);
        }
        catch (GitException)
        {
            throw ApiException.Invalid("repo_unreachable");
        }
    }

    private static async Task<IReadOnlyList<MemoryEventDto>> EventsAsync(string id, ProjectRepository projects, MemoryRepository memory, CancellationToken cancellationToken)
    {
        var project = await ProjectAsync(id, projects, cancellationToken);
        return [.. (await memory.ListEventsAsync(project.Id, cancellationToken: cancellationToken)).Select(ToDto)];
    }

    private static async Task<TaskMemoryDto> TaskAsync(string id, TaskRepository tasks, MemoryRepository memory, CancellationToken cancellationToken)
    {
        var taskId = TaskViews.ParseId(id, "task_unknown");
        if (await tasks.GetAsync(taskId, cancellationToken) is null)
        {
            throw ApiException.NotFound("task_unknown", id);
        }

        var row = await memory.TaskMemoryAsync(taskId, cancellationToken);
        return new TaskMemoryDto([.. row.Given.Select(ToDto)], [.. row.Cited.Select(FactIds.Format)], [.. row.Learned.Select(ToDto)], row.Dropped);
    }

    private static async Task<IResult> AddAsync(
        string id, MemoryFactInputDto input, ClaimsPrincipal user, ProjectRepository projects, MemoryRepository memory, CancellationToken cancellationToken)
    {
        var project = await ProjectAsync(id, projects, cancellationToken);
        var fact = await Run(() => memory.AddAsync(project.Id, ToInput(input), Access.ActorOf(user), cancellationToken));
        return Results.Created($"/api/memory/{FactIds.Format(fact.Id)}", ToDto(fact));
    }

    private static async Task<MemoryFactDto> UpdateAsync(
        string id, MemoryFactInputDto input, ClaimsPrincipal user, MemoryRepository memory, CancellationToken cancellationToken) =>
        ToDto(await Run(() => memory.UpdateAsync(FactId(id), ToInput(input), Access.ActorOf(user), cancellationToken)));

    private static async Task<IResult> ReviewAsync(
        string id, MemoryReviewInput input, ClaimsPrincipal user, MemoryRepository memory, CancellationToken cancellationToken)
    {
        var action = input.Action switch
        {
            "accept" => MemoryReviewAction.Accept,
            "keep_existing" => MemoryReviewAction.KeepExisting,
            "keep_both" => MemoryReviewAction.KeepBoth,
            "confirm" => MemoryReviewAction.Confirm,
            "retire" => MemoryReviewAction.Retire,
            "restore" => MemoryReviewAction.Restore,
            _ => throw ApiException.Invalid("invalid_payload"),
        };
        await Run(async () =>
        {
            await memory.ReviewAsync(FactId(id), action, Access.ActorOf(user), cancellationToken);
            return true;
        });
        return Results.NoContent();
    }

    private static async Task<IResult> ExportAsync(
        string id, ClaimsPrincipal user, ProjectRepository projects, MemoryRepository memory, CancellationToken cancellationToken)
    {
        var project = await ProjectAsync(id, projects, cancellationToken);
        return Results.Text(await memory.ExportAsync(project.Id, project.Name, Access.ActorOf(user), cancellationToken), "text/markdown; charset=utf-8");
    }

    private static async Task<T> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (MemoryException e)
        {
            var parameters = e.FactId is { } fact ? new Dictionary<string, object> { ["id"] = FactIds.Format(fact) } : null;
            throw e.Code switch
            {
                "fact_unknown" => new ApiException(StatusCodes.Status404NotFound, e.Code, parameters),
                "fact_invalid_state" => ApiException.Conflict(e.Code, parameters),
                _ => ApiException.Invalid(e.Code, parameters),
            };
        }
    }

    private static long FactId(string id) => FactIds.Parse(id) ?? throw ApiException.NotFound("fact_unknown", id);

    private static async Task<Domain.Project> ProjectAsync(string id, ProjectRepository projects, CancellationToken cancellationToken) =>
        await projects.GetAsync(TaskViews.ParseId(id, "project_unknown"), cancellationToken) ?? throw ApiException.NotFound("project_unknown", id);

    private static FactInput ToInput(MemoryFactInputDto input)
    {
        var type = MemoryMarkdown.ParseType(input.Type ?? "") ?? throw ApiException.Invalid("fact_invalid");
        var evidence = input.Evidence?.Select(e => new Evidence(e.Kind switch
        {
            "doc" => EvidenceKind.Doc,
            "code" => EvidenceKind.Code,
            "ticket" => EvidenceKind.Ticket,
            "pr_comment" => EvidenceKind.PrComment,
            "log" => EvidenceKind.Log,
            "human" => EvidenceKind.Human,
            _ => throw ApiException.Invalid("fact_invalid"),
        }, e.Ref ?? "", e.Quote)).ToList();
        return new FactInput(type, input.Area ?? "", input.Text ?? "", input.Scope ?? [], evidence);
    }

    public static MemoryFactDto ToDto(MemoryFact fact) => new(
        FactIds.Format(fact.Id),
        TaskViews.Id(fact.ProjectId),
        MemoryMarkdown.TypeName(fact.Type),
        fact.Area,
        fact.Text,
        fact.Scope,
        [.. fact.Evidence.Select(e => new EvidenceDto(DbValues.EvidenceKind.ToDb(e.Kind), e.Ref, e.Quote))],
        new MemorySourceDto(
            DbValues.FactSourceKind.ToDb(fact.Source.Kind),
            fact.Source.TaskId is { } task ? TaskViews.Id(task) : null,
            fact.Source.Step is { } step ? DbValues.StepKind.ToDb(step) : null,
            fact.Source.Author),
        DbValues.FactStatus.ToDb(fact.Status),
        fact.Supersedes is { } supersedes ? FactIds.Format(supersedes) : null,
        fact.Conflict is { } conflict
            ? new MemoryConflictDto(FactIds.Format(conflict.FactId), conflict.Note,
                conflict.Change is { } change ? DbValues.ConflictChange.ToDb(change) : null, conflict.From is { } from ? FactIds.Format(from) : null)
            : null,
        fact.StaleReason is { } stale
            ? new StaleReasonDto(stale.Code, stale.Path, stale.Count, stale.TaskId is { } t ? TaskViews.Id(t) : null, stale.Note,
                stale.FactId is { } f ? FactIds.Format(f) : null, stale.Days)
            : null,
        fact.CreatedAt.ToUnixTimeMilliseconds(),
        fact.UpdatedAt.ToUnixTimeMilliseconds(),
        TaskViews.Ms(fact.ConfirmedAt),
        fact.Given,
        fact.Cited,
        TaskViews.Ms(fact.LastGivenAt));

    private static MemoryEventDto ToDto(MemoryEventRow e) => new(
        e.Id,
        TaskViews.Id(e.ProjectId),
        e.At.ToUnixTimeMilliseconds(),
        DbValues.MemoryEventKind.ToDb(e.Kind),
        DbValues.MemoryActor.ToDb(e.Actor),
        e.FactId is { } fact ? FactIds.Format(fact) : null,
        e.TaskId is { } task ? TaskViews.Id(task) : null,
        e.Checked is null && e.Flagged is null ? null : new MemoryCountsDto(e.Checked, e.Flagged),
        e.Resolution is { } resolution ? DbValues.MemoryReviewAction.ToDb(resolution) : null,
        e.Note);
}

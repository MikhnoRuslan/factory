using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Domain.Readiness;

namespace Factory.Api.Api;

public sealed record ReadinessFixDto(string Path, string Value);

public sealed record ReadinessItemDto(
    string Group, string Key, string Status, string Code, IReadOnlyDictionary<string, string>? Params, string? Output, ReadinessFixDto? Fix);

/// <summary>
/// A project's latest readiness check (UI: <c>ProjectCheck</c>). <see cref="Status"/> is <c>none</c> before the first
/// one; <see cref="Stale"/> says the profile changed since it ran. A check asked for or running shows what it found so
/// far: <see cref="Running"/> is the group it checks now, <see cref="Checked"/> the groups it finished.
/// </summary>
public sealed record ProjectCheckDto(
    string ProjectId,
    string Status,
    string? Verdict,
    bool Stale,
    int? ProfileVersion,
    int CurrentVersion,
    string? Commit,
    string? Error,
    long? RequestedAt,
    long? StartedAt,
    long? FinishedAt,
    IReadOnlyList<ReadinessItemDto> Items,
    string? Running = null,
    IReadOnlyList<string>? Checked = null);

public sealed record ReadinessFixInput(string Key);

/// <summary>
/// The readiness check of a project (T-035): read the latest one, ask for a new one, apply the fix an item offers. The
/// check runs in the background (<c>ReadinessWorker</c>); a <c>project_checked</c> live event says it changed.
/// </summary>
public static class ReadinessEndpoints
{
    public static void MapReadinessEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/projects/{id}/check", GetAsync);
        api.MapPost("/projects/{id}/check", RequestAsync);
        api.MapPost("/projects/{id}/check/fix", FixAsync);
    }

    private static async Task<ProjectCheckDto> GetAsync(
        string id, ProjectCheckRepository checks, ProfileRepository profiles, CancellationToken cancellationToken)
    {
        var (projectId, current) = await CurrentAsync(id, profiles, cancellationToken);
        return ToDto(projectId, current.Version, await checks.GetAsync(projectId, cancellationToken));
    }

    /// <summary>202 with the check as it stands: asked for now, or already asked for and not started yet.</summary>
    private static async Task<IResult> RequestAsync(
        string id, ProjectCheckRepository checks, ProfileRepository profiles, CancellationToken cancellationToken)
    {
        var (projectId, current) = await CurrentAsync(id, profiles, cancellationToken);
        await checks.RequestAsync(projectId, current.Version, cancellationToken);
        return Results.Accepted($"/api/projects/{id}/check", ToDto(projectId, current.Version, await checks.GetAsync(projectId, cancellationToken)));
    }

    /// <summary>
    /// Writes the fix of the item into the profile as a new version and asks for a new check. 409 when the latest check
    /// has no such item with a fix; 422 with the field errors when the fixed profile is not valid.
    /// </summary>
    private static async Task<IResult> FixAsync(
        string id, ReadinessFixInput input, ProjectCheckRepository checks, ProfileRepository profiles, LiveEvents live,
        CancellationToken cancellationToken)
    {
        var (projectId, current) = await CurrentAsync(id, profiles, cancellationToken);
        // Only a finished check of this very profile: an older report's fix could undo a newer edit.
        var check = await checks.GetAsync(projectId, cancellationToken);
        var fix = check is { Status: ProjectCheckStatus.Done } && check.ProfileVersion == current.Version
            ? ReadinessJson.Read(check.ReportJson).FirstOrDefault(i => i.Key == input.Key)?.Fix
            : null;
        if (fix is null)
        {
            throw ApiException.Conflict("readiness_fix_unknown", new Dictionary<string, object> { ["key"] = input.Key });
        }

        var document = (JsonObject)JsonNode.Parse(current.ProfileJson)!;
        Apply(document, fix);
        var result = ProfileLoader.FromJson(document.ToJsonString());
        if (!result.IsValid)
        {
            return Results.Json(result.Errors.Select(ProfileViews.ToDto).ToList(), statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var saved = await profiles.AddVersionIfCurrentAsync(projectId, current.Version, ProfileSource.Ui, result.Document!.ToJsonString(), cancellationToken)
            ?? throw ApiException.Conflict("profile_outdated", new Dictionary<string, object> { ["version"] = current.Version });

        await live.ProfileUpdatedAsync(projectId, cancellationToken);
        await checks.RequestAsync(projectId, saved.Version, cancellationToken);
        return Results.Ok(ToDto(projectId, saved.Version, await checks.GetAsync(projectId, cancellationToken)));
    }

    /// <summary>Writes the value at the dotted path, making the objects on the way.</summary>
    public static void Apply(JsonObject document, ReadinessFix fix)
    {
        var parts = fix.Path.Split('.');
        var node = document;
        foreach (var part in parts[..^1])
        {
            if (node[part] is not JsonObject child)
            {
                child = [];
                node[part] = child;
            }

            node = child;
        }

        node[parts[^1]] = fix.Value;
    }

    public static ProjectCheckDto ToDto(long projectId, int currentVersion, ProjectCheck? check)
    {
        if (check is null)
        {
            return new ProjectCheckDto(TaskViews.Id(projectId), "none", null, false, null, currentVersion, null, null, null, null, null, []);
        }

        // A new check starts from nothing: the previous items would read as the new ones.
        var going = check.Status is ProjectCheckStatus.Requested or ProjectCheckStatus.Running;
        var progress = going ? ReadinessJson.ReadProgress(check.ProgressJson) : null;
        var items = going ? progress?.Items ?? [] : ReadinessJson.Read(check.ReportJson);
        var done = check.Status == ProjectCheckStatus.Done;
        return new ProjectCheckDto(
            TaskViews.Id(projectId),
            DbValues.ProjectCheckStatus.ToDb(check.Status),
            done ? Snake(ReadinessVerdict.Of(items)) : check.Status == ProjectCheckStatus.Failed ? "failed" : null,
            (done || check.Status == ProjectCheckStatus.Failed) && check.ProfileVersion != currentVersion,
            check.ProfileVersion,
            currentVersion,
            check.Commit,
            check.Error,
            check.RequestedAt.ToUnixTimeMilliseconds(),
            check.StartedAt?.ToUnixTimeMilliseconds(),
            check.FinishedAt?.ToUnixTimeMilliseconds(),
            [.. items.Select(i => new ReadinessItemDto(
                Snake(i.Group), i.Key, Snake(i.Status), i.Code, i.Params, i.Output, i.Fix is null ? null : new ReadinessFixDto(i.Fix.Path, i.Fix.Value)))],
            progress?.Running is { } running ? Snake(running) : null,
            going ? [.. (progress?.Checked ?? []).Select(Snake)] : null);
    }

    private static string Snake<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static async Task<(long ProjectId, ProjectProfile Current)> CurrentAsync(string id, ProfileRepository profiles, CancellationToken cancellationToken)
    {
        var projectId = TaskViews.ParseId(id, "project_unknown");
        var current = await profiles.GetCurrentAsync(projectId, cancellationToken) ?? throw ApiException.NotFound("project_unknown", id);
        return (projectId, current);
    }
}

using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Domain;
using Factory.Domain.Profiles;

namespace Factory.Api.Api;

/// <summary>
/// Project profiles (T-021, ADR-0009): the settings screen's view, saving it as a new version, the pending repository
/// change and the export as <c>factory.yaml</c>. Every save goes through the loader, so the UI gets the same codes the
/// repository import gets.
/// </summary>
public static class ProfileEndpoints
{
    public static void MapProfileEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/projects/{id}/profile", GetAsync);
        api.MapPut("/projects/{id}/profile", SaveAsync);
        api.MapPost("/projects/{id}/profile/import", ImportAsync);
        api.MapGet("/projects/{id}/profile/yaml", ExportAsync);
    }

    private static async Task<ProfileDto> GetAsync(string id, ProfileRepository profiles, ProjectFilesRepository files, CancellationToken cancellationToken)
    {
        var (projectId, current, profile) = await CurrentAsync(id, profiles, cancellationToken);

        // Custom steps choose from the skills the steps will find (T-046): the stored ones when files come from the factory.
        ProjectFileTree? stored = null;
        if (await files.GetSourceAsync(projectId, cancellationToken) == FilesSource.Factory
            && await files.GetVersionAsync(projectId, null, cancellationToken) is { } version)
        {
            stored = await files.GetFilesAsync(projectId, version.Version, cancellationToken);
        }

        return ProfileViews.ToDto(
            projectId, current.Version, profile, await profiles.GetRepoChangeAsync(projectId, cancellationToken), ProfileViews.SkillOptions(profile, stored));
    }

    /// <summary>200 with no errors when saved; 422 with the field errors when the profile is not valid, nothing saved.</summary>
    private static async Task<IResult> SaveAsync(
        string id, ProfileDto edited, ProfileRepository profiles, LiveEvents live, CancellationToken cancellationToken)
    {
        var (projectId, current, _) = await CurrentAsync(id, profiles, cancellationToken);

        // The screen sends every field it shows: saved over a newer version, it would undo that version's changes.
        if (edited.Version != current.Version)
        {
            throw ApiException.Conflict("profile_outdated", new Dictionary<string, object> { ["version"] = current.Version });
        }

        var document = ProfileViews.Apply((JsonObject)JsonNode.Parse(current.ProfileJson)!, edited);
        var result = ProfileLoader.FromJson(document.ToJsonString());
        if (!result.IsValid)
        {
            return Results.Json(result.Errors.Select(ProfileViews.ToDto).ToList(), statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        // Checked again where the version is written: another save may have come in since the check above.
        if (await profiles.AddVersionIfCurrentAsync(projectId, current.Version, ProfileSource.Ui, result.Document!.ToJsonString(), cancellationToken) is null)
        {
            var latest = await profiles.GetCurrentAsync(projectId, cancellationToken);
            throw ApiException.Conflict("profile_outdated", new Dictionary<string, object> { ["version"] = latest?.Version ?? current.Version });
        }

        await live.ProfileUpdatedAsync(projectId, cancellationToken);
        return Results.Ok(Array.Empty<ValidationErrorDto>());
    }

    /// <summary>Imports the change the repository has; 409 when there is none that can be imported.</summary>
    private static async Task<IResult> ImportAsync(
        string id, ProfileRepository profiles, ProjectCheckRepository checks, LiveEvents live, CancellationToken cancellationToken)
    {
        var (projectId, _, _) = await CurrentAsync(id, profiles, cancellationToken);
        if (await profiles.GetRepoChangeAsync(projectId, cancellationToken) is not { CanImport: true } change
            || await profiles.ImportRepoChangeAsync(projectId, change.RepoCommit, cancellationToken) is not { } imported)
        {
            throw ApiException.Conflict("invalid_state", new Dictionary<string, object> { ["id"] = id });
        }

        // An imported profile may bring other commands and steps: it is checked again (T-035).
        await checks.RequestAsync(projectId, imported.Version, cancellationToken);

        await live.ProfileUpdatedAsync(projectId, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ExportAsync(string id, ProfileRepository profiles, CancellationToken cancellationToken)
    {
        var (_, current, _) = await CurrentAsync(id, profiles, cancellationToken);
        var document = ProfileLoader.FromJson(current.ProfileJson).Document!;
        return Results.Text(ProfileYaml.Write(document, header: "Exported from Dark Factory"), "application/yaml");
    }

    private static async Task<(long ProjectId, ProjectProfile Current, FactoryProfile Profile)> CurrentAsync(
        string id, ProfileRepository profiles, CancellationToken cancellationToken)
    {
        var projectId = TaskViews.ParseId(id, "project_unknown");
        var current = await profiles.GetCurrentAsync(projectId, cancellationToken) ?? throw ApiException.NotFound("project_unknown", id);
        var profile = ProfileLoader.FromJson(current.ProfileJson).Profile
            ?? throw new InvalidOperationException($"Stored profile {current.Version} of project {projectId} is invalid.");
        return (projectId, current, profile);
    }
}

/// <summary>
/// Subscription limits for the top bar (UI: <c>Limits</c>, T-028): the used share of each provider's windows as a
/// fraction (0.38 is 38%), the status against the factory's budget, and Codex's tokens today. Codex's windows are null
/// until one of its sessions has reported them.
/// </summary>
public static class LimitEndpoints
{
    public static void MapLimitEndpoints(this IEndpointRouteBuilder api) => api.MapGet("/limits", GetAsync);

    private static async Task<LimitsDto> GetAsync(SubscriptionLimits limits, CancellationToken cancellationToken)
    {
        var snapshot = await limits.GetAsync(cancellationToken);
        var (claude, codex) = (snapshot.Claude, snapshot.Codex);
        return new LimitsDto(
            new ClaudeLimitsDto(Used(claude, "five_hour") ?? 0, Used(claude, "seven_day") ?? 0, DbValues.LimitStatus.ToDb(claude.Budget.Status)),
            new CodexLimitsDto(Used(codex, "five_hour"), Used(codex, "seven_day"), DbValues.LimitStatus.ToDb(codex.Budget.Status), codex.TokensToday));
    }

    private static double? Used(ProviderLimits provider, string window) =>
        provider[window] is { } reading ? (double)(reading.UsedPercent / 100) : null;
}

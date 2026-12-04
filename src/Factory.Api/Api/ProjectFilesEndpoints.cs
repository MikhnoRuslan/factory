using System.Text;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Domain;
using Factory.Domain.Profiles;

namespace Factory.Api.Api;

// Files the factory stores for a project (T-036), in the shapes of src/Factory.Web/src/api/types.ts.

public sealed record FilesVersionDto(int Number, string Origin, long CreatedAt, int Files, long Bytes);

public sealed record FileEntryDto(string Path, long Size, bool Executable, bool Binary);

/// <summary>A skill folder of the version: where it is, the steps the profile binds it to, what Codex ignores of it.</summary>
public sealed record FilesSkillDto(string Name, string Folder, string ProfilePath, IReadOnlyList<string> Steps, int Files, long Bytes, bool AllowedTools);

public sealed record FileIssueDto(string Path, string Code, bool Blocking, IReadOnlyDictionary<string, object>? Params = null, int? Line = null);

public sealed record ProjectFilesDto(
    string ProjectId, string Source, int ProfileVersion, FilesVersionDto? Version, IReadOnlyList<FileEntryDto> Files,
    IReadOnlyList<FilesSkillDto> Skills, IReadOnlyList<FileIssueDto> Issues);

/// <summary>A file's content: <c>Text</c> for text files, <c>Base64</c> for binary ones.</summary>
public sealed record FileContentDto(string Path, int Version, bool Executable, bool Binary, string? Text = null, string? Base64 = null);

public sealed record FileChangeDto(string Path, string Change, string? Diff = null);

/// <summary>A new or changed file, as text or as bytes (<c>Base64</c>), on top of <c>BaseVersion</c> (0: none yet).</summary>
public sealed record SaveFileInput(string Path, int BaseVersion, string? Text = null, string? Base64 = null, bool? Executable = null);

/// <summary>
/// An import from a zip archive (<c>Zip</c>, Base64) or a folder on the server; <c>Apply</c> false only previews it.
/// An apply that carries the preview's <c>Digest</c> is refused when the source gives other files now.
/// </summary>
public sealed record ImportFilesInput(int BaseVersion, bool Apply, string? Zip = null, string? ServerPath = null, string? Digest = null);

/// <summary>What an import would change; <c>Digest</c> names the files it read, for the apply that follows.</summary>
public sealed record ImportPreviewDto(
    IReadOnlyList<FileChangeDto> Changes, IReadOnlyList<FileIssueDto> Issues, FilesVersionDto? Version = null, string? Digest = null);

public sealed record FilesSourceInput(string Source);

/// <summary>The steps a skill folder is bound to in the profile (<c>skills[].steps</c>), saved on top of <c>ProfileVersion</c>.</summary>
public sealed record SkillStepsInput(string Folder, IReadOnlyList<string> Steps, int ProfileVersion);

/// <summary>
/// Stored project files (T-036): the source switch, versions with history and diffs, reading and changing a file, zip
/// import and export, and binding a skill to steps. Every change is checked like an import and saved as a new version.
/// </summary>
public static class ProjectFilesEndpoints
{
    public static void MapProjectFilesEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/projects/{id}/files", GetAsync);
        api.MapGet("/projects/{id}/files/versions", VersionsAsync);
        api.MapGet("/projects/{id}/files/versions/{version:int}/changes", ChangesAsync);
        api.MapGet("/projects/{id}/files/content", ContentAsync);
        api.MapPut("/projects/{id}/files/content", SaveAsync);
        api.MapDelete("/projects/{id}/files", DeleteAsync);
        api.MapPost("/projects/{id}/files/import", ImportAsync);
        api.MapGet("/projects/{id}/files/export", ExportAsync);
        api.MapPut("/projects/{id}/files/source", SourceAsync);
        api.MapPut("/projects/{id}/files/skill-steps", SkillStepsAsync);
    }

    private static async Task<ProjectFilesDto> GetAsync(
        string id, int? version, ProjectFilesRepository files, ProfileRepository profiles, CancellationToken cancellationToken)
    {
        var (projectId, source) = await ProjectAsync(id, files, cancellationToken);
        var info = await files.GetVersionAsync(projectId, version, cancellationToken);
        if (version is not null && info is null)
        {
            throw ApiException.NotFound("files_version_unknown", version.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var tree = info is null ? ProjectFileTree.Empty : await files.GetFilesAsync(projectId, info.Version, cancellationToken);
        var current = await profiles.GetCurrentAsync(projectId, cancellationToken) ?? throw ApiException.NotFound("project_unknown", id);
        var profile = ProfileLoader.FromJson(current.ProfileJson).Profile;
        var skills = tree.SkillFolders.Select(folder =>
        {
            var profilePath = ProjectFiles.ProfilePath(folder);
            var content = tree.Folder(folder);
            var front = ProjectFiles.FrontMatter(tree.Text($"{folder}/{ProjectFiles.SkillFile}") ?? "");
            return new FilesSkillDto(
                ProjectFiles.SkillName(folder), folder, profilePath,
                [.. profile?.Skills.Where(s => s.Path.Trim('/') == profilePath).SelectMany(s => s.Steps).Distinct() ?? []],
                content.Count, content.Values.Sum(f => (long)f.Content.Length), front?.ContainsKey("allowed-tools") == true);
        }).ToList();
        return new ProjectFilesDto(
            TaskViews.Id(projectId), DbValues.FilesSource.ToDb(source), current.Version, info is null ? null : ToDto(info),
            [.. tree.Files.Select(f => new FileEntryDto(f.Path, f.Content.Length, f.Executable, f.IsBinary))],
            skills, [.. ProjectFiles.Check(tree).Select(ToDto)]);
    }

    private static async Task<IReadOnlyList<FilesVersionDto>> VersionsAsync(string id, ProjectFilesRepository files, CancellationToken cancellationToken)
    {
        var (projectId, _) = await ProjectAsync(id, files, cancellationToken);
        return [.. (await files.ListVersionsAsync(projectId, cancellationToken)).Select(ToDto)];
    }

    /// <summary>What a version changed against the one before it.</summary>
    private static async Task<IReadOnlyList<FileChangeDto>> ChangesAsync(string id, int version, ProjectFilesRepository files, CancellationToken cancellationToken)
    {
        var (projectId, _) = await ProjectAsync(id, files, cancellationToken);
        if (await files.GetVersionAsync(projectId, version, cancellationToken) is null)
        {
            throw ApiException.NotFound("files_version_unknown", version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var before = version > 1 ? await files.GetFilesAsync(projectId, version - 1, cancellationToken) : ProjectFileTree.Empty;
        var after = await files.GetFilesAsync(projectId, version, cancellationToken);
        return [.. ProjectFiles.Diff(before, after).Select(ToDto)];
    }

    private static async Task<FileContentDto> ContentAsync(
        string id, string path, int? version, ProjectFilesRepository files, CancellationToken cancellationToken)
    {
        var (projectId, _) = await ProjectAsync(id, files, cancellationToken);
        var info = await files.GetVersionAsync(projectId, version, cancellationToken) ?? throw ApiException.NotFound("file_unknown", path);
        var file = (await files.GetFilesAsync(projectId, info.Version, cancellationToken)).Get(path) ?? throw ApiException.NotFound("file_unknown", path);
        return file.IsBinary
            ? new FileContentDto(file.Path, info.Version, file.Executable, true, Base64: Convert.ToBase64String(file.Content))
            : new FileContentDto(file.Path, info.Version, file.Executable, false, Text: file.Text());
    }

    /// <summary>Adds or replaces one file; 422 with the issues when the new version would not pass the checks.</summary>
    private static async Task<IResult> SaveAsync(string id, SaveFileInput input, ProjectFilesRepository files, LiveEvents live, CancellationToken cancellationToken)
    {
        var (projectId, _) = await ProjectAsync(id, files, cancellationToken);
        var path = ProjectFiles.NormalizePath(input.Path ?? "") is { } normalized && ProjectFiles.IsStoredPath(normalized)
            ? normalized
            : throw ApiException.Invalid("file_path_invalid", new Dictionary<string, object> { ["path"] = input.Path ?? "" });
        byte[] content;
        try
        {
            content = input.Base64 is not null ? Convert.FromBase64String(input.Base64) : Encoding.UTF8.GetBytes(input.Text ?? "");
        }
        catch (FormatException)
        {
            throw ApiException.Invalid("file_content_invalid");
        }

        var tree = await CurrentTreeAsync(projectId, input.BaseVersion, files, cancellationToken);
        var file = ProjectFiles.Normalize(new ProjectFile(path, content, input.Executable ?? tree.Get(path)?.Executable ?? false));
        return await SaveVersionAsync(projectId, input.BaseVersion, FilesOrigin.Ui, tree.With(file), files, live, cancellationToken);
    }

    /// <summary>Removes a file, or a folder with all its files (a whole skill).</summary>
    private static async Task<IResult> DeleteAsync(string id, string path, int baseVersion, ProjectFilesRepository files, LiveEvents live, CancellationToken cancellationToken)
    {
        var (projectId, _) = await ProjectAsync(id, files, cancellationToken);
        var tree = await CurrentTreeAsync(projectId, baseVersion, files, cancellationToken);
        var next = tree.Without(path.TrimEnd('/'));
        if (next.Count == tree.Count)
        {
            throw ApiException.NotFound("file_unknown", path);
        }

        return await SaveVersionAsync(projectId, baseVersion, FilesOrigin.Ui, next, files, live, cancellationToken);
    }

    /// <summary>
    /// Previews an import (the change against the current version and the issues) or applies it; 422 with the preview
    /// when it cannot be applied.
    /// </summary>
    private static async Task<IResult> ImportAsync(string id, ImportFilesInput input, ProjectFilesRepository files, LiveEvents live, CancellationToken cancellationToken)
    {
        var (projectId, _) = await ProjectAsync(id, files, cancellationToken);
        IReadOnlyList<ImportEntry> entries;
        try
        {
            if (input.Zip is { } zip)
            {
                using var stream = new MemoryStream(Convert.FromBase64String(zip));
                entries = ProjectFilesImport.FromZip(stream);
            }
            else if (!string.IsNullOrWhiteSpace(input.ServerPath))
            {
                entries = ProjectFilesImport.FromDirectory(input.ServerPath);
            }
            else
            {
                throw ApiException.Invalid("files_import_empty");
            }
        }
        catch (ImportLinkException e)
        {
            throw ApiException.Invalid("files_path_link", new Dictionary<string, object> { ["path"] = e.Path });
        }
        catch (Exception e) when (e is FormatException or InvalidDataException)
        {
            throw ApiException.Invalid("files_archive_invalid");
        }
        catch (Exception e) when (e is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
            throw ApiException.Invalid("files_path_missing", new Dictionary<string, object> { ["path"] = input.ServerPath ?? "" });
        }

        var current = await CurrentTreeAsync(projectId, input.BaseVersion, files, cancellationToken);
        var result = ProjectFilesImport.Import(entries, current);
        if (result.Tree.Files.Count == 0)
        {
            // Nothing the factory keeps (a folder without .factory/, .claude/skills/ or rule files): not an empty version.
            throw ApiException.Invalid("files_import_nothing");
        }

        var preview = new ImportPreviewDto([.. result.Changes.Select(ToDto)], [.. result.Issues.Select(ToDto)], Digest: result.Digest);
        if (!input.Apply)
        {
            return Results.Ok(preview);
        }

        if (input.Digest is { } digest && digest != result.Digest)
        {
            throw ApiException.Conflict("files_import_changed");
        }


        if (!result.IsValid)
        {
            return Results.Json(preview, statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var saved = await files.AddVersionIfCurrentAsync(projectId, input.BaseVersion, FilesOrigin.Import, result.Tree, cancellationToken)
            ?? throw Outdated(await files.GetVersionAsync(projectId, null, cancellationToken));
        await live.ProfileUpdatedAsync(projectId, cancellationToken);
        return Results.Ok(preview with { Version = ToDto(saved) });
    }

    private static async Task<IResult> ExportAsync(string id, int? version, ProjectFilesRepository files, CancellationToken cancellationToken)
    {
        var (projectId, _) = await ProjectAsync(id, files, cancellationToken);
        var info = await files.GetVersionAsync(projectId, version, cancellationToken);
        var tree = info is null ? ProjectFileTree.Empty : await files.GetFilesAsync(projectId, info.Version, cancellationToken);
        return Results.File(ProjectFilesImport.ToZip(tree), "application/zip", $"project-files-v{info?.Version ?? 0}.zip");
    }

    private static async Task<IResult> SourceAsync(string id, FilesSourceInput input, ProjectFilesRepository files, LiveEvents live, CancellationToken cancellationToken)
    {
        var (projectId, _) = await ProjectAsync(id, files, cancellationToken);
        var source = input.Source switch
        {
            "repo" => FilesSource.Repo,
            "factory" => FilesSource.Factory,
            _ => throw ApiException.Invalid("files_source_invalid", new Dictionary<string, object> { ["source"] = input.Source ?? "" }),
        };
        await files.SetSourceAsync(projectId, source, cancellationToken);
        await live.ProfileUpdatedAsync(projectId, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// Binds a skill folder to steps in the profile (<c>skills[]</c>), as a new profile version; no steps removes the
    /// binding. 422 with the loader's errors (an unknown step), 409 when the profile changed meanwhile.
    /// </summary>
    private static async Task<IResult> SkillStepsAsync(
        string id, SkillStepsInput input, ProfileRepository profiles, LiveEvents live, CancellationToken cancellationToken)
    {
        var projectId = TaskViews.ParseId(id, "project_unknown");
        var current = await profiles.GetCurrentAsync(projectId, cancellationToken) ?? throw ApiException.NotFound("project_unknown", id);
        if (current.Version != input.ProfileVersion)
        {
            throw ApiException.Conflict("profile_outdated", new Dictionary<string, object> { ["version"] = current.Version });
        }

        var document = (JsonObject)JsonNode.Parse(current.ProfileJson)!;
        var result = ProfileLoader.FromJson(BindSkill(document, ProjectFiles.ProfilePath(input.Folder.Trim('/')), input.Steps).ToJsonString());
        if (!result.IsValid)
        {
            return Results.Json(result.Errors.Select(ProfileViews.ToDto).ToList(), statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        if (await profiles.AddVersionIfCurrentAsync(projectId, current.Version, ProfileSource.Ui, result.Document!.ToJsonString(), cancellationToken) is null)
        {
            var latest = await profiles.GetCurrentAsync(projectId, cancellationToken);
            throw ApiException.Conflict("profile_outdated", new Dictionary<string, object> { ["version"] = latest?.Version ?? current.Version });
        }

        await live.ProfileUpdatedAsync(projectId, cancellationToken);
        return Results.Ok(Array.Empty<ValidationErrorDto>());
    }

    /// <summary>The profile document with <paramref name="path"/> bound to exactly <paramref name="steps"/> (none: unbound).</summary>
    public static JsonObject BindSkill(JsonObject document, string path, IReadOnlyList<string> steps)
    {
        var skills = document["skills"] as JsonArray ?? [];
        var kept = skills.OfType<JsonObject>().Where(s => ((string?)s["path"])?.Trim('/') != path).Select(s => s.DeepClone()).ToList();
        if (steps.Count > 0)
        {
            kept.Add(new JsonObject { ["path"] = path, ["steps"] = new JsonArray([.. steps.Distinct().Select(s => (JsonNode)s)]) });
        }

        document["skills"] = new JsonArray([.. kept]);
        return document;
    }

    private static async Task<(long ProjectId, FilesSource Source)> ProjectAsync(string id, ProjectFilesRepository files, CancellationToken cancellationToken)
    {
        var projectId = TaskViews.ParseId(id, "project_unknown");
        var source = await files.GetSourceAsync(projectId, cancellationToken) ?? throw ApiException.NotFound("project_unknown", id);
        return (projectId, source);
    }

    /// <summary>The tree of <paramref name="baseVersion"/>, which must be the current version: a change is made on what the user saw.</summary>
    private static async Task<ProjectFileTree> CurrentTreeAsync(long projectId, int baseVersion, ProjectFilesRepository files, CancellationToken cancellationToken)
    {
        var current = await files.GetVersionAsync(projectId, null, cancellationToken);
        if ((current?.Version ?? 0) != baseVersion)
        {
            throw Outdated(current);
        }

        return current is null ? ProjectFileTree.Empty : await files.GetFilesAsync(projectId, current.Version, cancellationToken);
    }

    private static async Task<IResult> SaveVersionAsync(
        long projectId, int baseVersion, FilesOrigin origin, ProjectFileTree tree, ProjectFilesRepository files, LiveEvents live,
        CancellationToken cancellationToken)
    {
        var issues = ProjectFiles.Check(tree);
        if (issues.Any(i => i.Blocking))
        {
            return Results.Json(issues.Select(ToDto).ToList(), statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var saved = await files.AddVersionIfCurrentAsync(projectId, baseVersion, origin, tree, cancellationToken)
            ?? throw Outdated(await files.GetVersionAsync(projectId, null, cancellationToken));

        // The stored skills are what custom steps choose from (T-046): the profile screen reloads its choices.
        await live.ProfileUpdatedAsync(projectId, cancellationToken);
        return Results.Ok(ToDto(saved));
    }

    private static ApiException Outdated(ProjectFilesVersion? current) =>
        ApiException.Conflict("files_outdated", new Dictionary<string, object> { ["version"] = current?.Version ?? 0 });

    private static FilesVersionDto ToDto(ProjectFilesVersion version) => new(
        version.Version, DbValues.FilesOrigin.ToDb(version.Origin), version.CreatedAt.ToUnixTimeMilliseconds(), version.FileCount, version.Bytes);

    private static FileIssueDto ToDto(ProjectFileIssue issue) => new(issue.Path, issue.Code, issue.Blocking, issue.Params, issue.Line);

    private static FileChangeDto ToDto(ProjectFileChange change) => new(change.Path, change.Change switch
    {
        FileChangeKind.Added => "added",
        FileChangeKind.Removed => "removed",
        _ => "modified",
    }, change.Diff);
}

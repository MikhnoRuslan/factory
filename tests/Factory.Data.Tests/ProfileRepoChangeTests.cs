using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Testing;
using Npgsql;

namespace Factory.Data.Tests;

/// <summary>Imported profiles in Factory DB and changes of .factory/ waiting for import (ADR-0009).</summary>
public sealed class ProfileRepoChangeTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    private const string Yaml = """
        version: 1
        tasks: { max_parallel: 3 }
        acceptance:
          tests:
            mutation: { min_score: 60 }
        """;

    [Fact]
    public async Task Imported_profile_is_stored_and_loads_back_valid()
    {
        var import = ProfileImport.Import(Folder("c1", Yaml));
        var project = await new ProjectRepository(DataSource).AddAsync(
            TestData.Project("orders-api"), import.Source, import.Document!.ToJsonString(), import.RepoCommit, Ct);

        var stored = await new ProfileRepository(DataSource).GetCurrentAsync(project.Id, Ct);
        var loaded = ProfileLoader.FromJson(stored!.ProfileJson);

        Assert.Equal((ProfileSource.Repo, "c1"), (stored.Source, stored.RepoCommit));
        Assert.Empty(loaded.Errors);
        Assert.True(JsonNode.DeepEquals(import.Document, loaded.Document));
        Assert.Equal(60, loaded.Profile!.Acceptance.Tests.Mutation.MinScore);
    }

    [Fact]
    public async Task Pending_change_is_imported_as_a_new_repo_version_and_removed()
    {
        var (project, profiles) = await ProjectWithDefaultsAsync();
        var change = ProfileImport.CheckRepository(Current(await profiles.GetCurrentAsync(project.Id, Ct)), null, Folder("c2", Yaml));
        await profiles.SaveRepoChangeAsync(project.Id, 1, "c2", change.Document!.ToJsonString(), change.Diff!.Text, null, Ct);

        var imported = await profiles.ImportRepoChangeAsync(project.Id, "c2", Ct);

        Assert.Equal((2, ProfileSource.Repo, "c2"), (imported!.Version, imported.Source, imported.RepoCommit));
        Assert.Null(await profiles.GetRepoChangeAsync(project.Id, Ct));
        Assert.Equal(imported, await profiles.GetLatestAsync(project.Id, ProfileSource.Repo, Ct));
    }

    [Fact]
    public async Task Import_of_a_commit_replaced_meanwhile_saves_nothing()
    {
        var (project, profiles) = await ProjectWithDefaultsAsync();
        await profiles.SaveRepoChangeAsync(project.Id, 1, "c2", "{}", "diff", null, Ct);
        await profiles.SaveRepoChangeAsync(project.Id, 1, "c3", "{}", "diff", null, Ct);

        var imported = await profiles.ImportRepoChangeAsync(project.Id, "c2", Ct);

        Assert.Null(imported);
        Assert.Equal(1, (await profiles.GetCurrentAsync(project.Id, Ct))!.Version);
        Assert.Equal("c3", (await profiles.GetRepoChangeAsync(project.Id, Ct))!.RepoCommit);
    }

    [Fact]
    public async Task Invalid_change_keeps_its_errors_and_cannot_be_imported()
    {
        var (project, profiles) = await ProjectWithDefaultsAsync();
        var check = ProfileImport.CheckRepository(ProfileLoader.Defaults().Document!, null, Folder("c2", "version: 1\nbogus: 1"));

        var saved = await profiles.SaveRepoChangeAsync(project.Id, 1, "c2", null, null, ProfileError.ToJson(check.Errors), Ct);

        Assert.False(saved!.CanImport);
        var errors = JsonNode.Parse(saved.ErrorsJson!)!.AsArray();
        Assert.Equal(("bogus", "unknown_key", 2), ((string?)errors[0]!["path"], (string?)errors[0]!["code"], (int?)errors[0]!["line"]));
        Assert.Null(await profiles.ImportRepoChangeAsync(project.Id, "c2", Ct));
    }

    [Fact]
    public async Task Same_commit_keeps_its_detection_time_and_a_new_one_moves_it()
    {
        var (project, profiles) = await ProjectWithDefaultsAsync();
        var first = await profiles.SaveRepoChangeAsync(project.Id, 1, "c2", "{}", "a", null, Ct);
        await Task.Delay(20, Ct);

        var again = await profiles.SaveRepoChangeAsync(project.Id, 1, "c2", "{}", "b", null, Ct);
        var newer = await profiles.SaveRepoChangeAsync(project.Id, 1, "c3", "{}", "c", null, Ct);

        Assert.Equal((first!.DetectedAt, "b"), (again!.DetectedAt, again.Diff));
        Assert.True(newer!.DetectedAt > first.DetectedAt);
    }

    [Fact]
    public async Task Check_made_before_an_import_does_not_bring_the_change_back()
    {
        var (project, profiles) = await ProjectWithDefaultsAsync();
        await profiles.SaveRepoChangeAsync(project.Id, 1, "c2", "{}", "diff", null, Ct);
        await profiles.ImportRepoChangeAsync(project.Id, "c2", Ct);

        // A poll that compared against version 1 finishes after the import made version 2.
        var stale = await profiles.SaveRepoChangeAsync(project.Id, 1, "c2", "{}", "diff", null, Ct);

        Assert.Null(stale);
        Assert.Null(await profiles.GetRepoChangeAsync(project.Id, Ct));
        Assert.Null(await profiles.ImportRepoChangeAsync(project.Id, "c2", Ct));
    }

    [Fact]
    public async Task Stale_check_does_not_clear_a_change()
    {
        var (project, profiles) = await ProjectWithDefaultsAsync();
        await profiles.AddVersionAsync(project.Id, ProfileSource.Ui, "{}", cancellationToken: Ct);
        await profiles.SaveRepoChangeAsync(project.Id, 2, "c3", "{}", "diff", null, Ct);

        Assert.False(await profiles.ClearRepoChangeAsync(project.Id, 1, Ct));
        Assert.NotNull(await profiles.GetRepoChangeAsync(project.Id, Ct));
    }

    [Fact]
    public async Task Cleared_change_is_gone()
    {
        var (project, profiles) = await ProjectWithDefaultsAsync();
        await profiles.SaveRepoChangeAsync(project.Id, 1, "c2", "{}", "a", null, Ct);

        Assert.True(await profiles.ClearRepoChangeAsync(project.Id, 1, Ct));

        Assert.Null(await profiles.GetRepoChangeAsync(project.Id, Ct));
    }

    [Theory]
    [InlineData("'{}'", "NULL", "NULL")]
    [InlineData("NULL", "'diff'", "NULL")]
    [InlineData("'{}'", "'diff'", "'[]'")]
    [InlineData("NULL", "NULL", "NULL")]
    public async Task Schema_rejects_a_change_that_is_neither_importable_nor_invalid(string profile, string diff, string errors)
    {
        var (project, _) = await ProjectWithDefaultsAsync();
        await using var insert = DataSource.CreateCommand(
            $"INSERT INTO profile_repo_changes (project_id, repo_commit, profile, diff, errors) VALUES ({project.Id}, 'c2', {profile}, {diff}, {errors})");

        var error = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync(Ct));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    [Fact]
    public async Task Latest_by_source_skips_versions_from_other_sources()
    {
        var (project, profiles) = await ProjectWithDefaultsAsync();
        await profiles.AddVersionAsync(project.Id, ProfileSource.Repo, "{}", "c2", Ct);
        await profiles.AddVersionAsync(project.Id, ProfileSource.Ui, "{}", cancellationToken: Ct);

        var latestRepo = await profiles.GetLatestAsync(project.Id, ProfileSource.Repo, Ct);

        Assert.Equal((2, "c2"), (latestRepo!.Version, latestRepo.RepoCommit));
        Assert.Null(await profiles.GetLatestAsync(project.Id + 1, ProfileSource.Repo, Ct));
    }

    private async Task<(Project Project, ProfileRepository Profiles)> ProjectWithDefaultsAsync()
    {
        var defaults = ProfileImport.Import(null);
        var project = await new ProjectRepository(DataSource).AddAsync(
            TestData.Project("orders-api"), defaults.Source, defaults.Document!.ToJsonString(), cancellationToken: Ct);
        return (project, new ProfileRepository(DataSource));
    }

    private static JsonObject Current(ProjectProfile? profile) => ProfileLoader.FromJson(profile!.ProfileJson).Document!;

    private static FactoryFolder Folder(string commit, string yaml) =>
        new(commit, new Dictionary<string, string> { [FactoryFolder.ProfileFile] = yaml });
}

using Factory.Domain;
using Factory.Domain.Profiles;
using Factory.Testing;

namespace Factory.Data.Tests;

/// <summary>Files the factory stores for a project (T-036): immutable versions, the source switch, the version a step pins.</summary>
public sealed class ProjectFilesRepositoryTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    private ProjectFilesRepository _files = null!;
    private long _project;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _files = new ProjectFilesRepository(DataSource);
        _project = (await new ProjectRepository(DataSource).AddAsync(TestData.Project("orders-api"), ProfileSource.Default, "{}", cancellationToken: Ct)).Id;
    }

    private static ProjectFileTree Tree(params (string Path, string Text)[] files) =>
        new(files.Select(f => ProjectFile.FromText(f.Path, f.Text)));

    [Fact]
    public async Task A_project_reads_its_repository_until_switched()
    {
        Assert.Equal(FilesSource.Repo, await _files.GetSourceAsync(_project, Ct));

        await _files.SetSourceAsync(_project, FilesSource.Factory, Ct);

        Assert.Equal(FilesSource.Factory, await _files.GetSourceAsync(_project, Ct));
        Assert.Null(await _files.GetSourceAsync(_project + 1000, Ct));
    }

    [Fact]
    public async Task Versions_are_saved_only_on_top_of_the_current_one_and_keep_their_files()
    {
        var first = await _files.AddVersionIfCurrentAsync(_project, 0, FilesOrigin.Import, Tree(("AGENTS.md", "Rules.")), Ct);
        var second = await _files.AddVersionIfCurrentAsync(
            _project, 1, FilesOrigin.Ui, Tree(("AGENTS.md", "Rules."), (".factory/prompts/a.md", "Prompt.")), Ct);
        var stale = await _files.AddVersionIfCurrentAsync(_project, 1, FilesOrigin.Ui, Tree(("AGENTS.md", "Lost.")), Ct);

        Assert.Equal((1, FilesOrigin.Import), (first!.Version, first.Origin));
        Assert.Equal(2, second!.Version);
        Assert.Null(stale);
        Assert.Equal("Rules.", (await _files.GetFilesAsync(_project, 1, Ct)).Text("AGENTS.md"));
        Assert.Equal(2, (await _files.GetFilesAsync(_project, 2, Ct)).Count);
        Assert.Equal(2, (await _files.GetVersionAsync(_project, cancellationToken: Ct))!.Version);
    }

    [Fact]
    public async Task A_step_keeps_the_file_version_its_first_run_pinned()
    {
        var task = (await new TaskRepository(DataSource).AddAsync(new NewTask(_project, TaskSource.Manual, null, "A task", "description"), Ct)).Task.Id;
        await using var command = DataSource.CreateCommand(
            $"INSERT INTO step_runs (task_id, kind, name, executor, status) VALUES ({task}, 'planning', 'Planning', 'claude', 'succeeded') RETURNING id");
        var step = (long)(await command.ExecuteScalarAsync(Ct))!;

        Assert.Equal(1, await _files.PinStepFilesVersionAsync(step, 1, Ct));
        Assert.Equal(1, await _files.PinStepFilesVersionAsync(step, 2, Ct));
    }
}

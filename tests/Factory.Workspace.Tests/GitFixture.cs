namespace Factory.Workspace.Tests;

/// <summary>
/// A throwaway "remote" repository (bare) with a working clone to push commits into it, plus a workspace root, all in
/// a temp folder removed after the test.
/// </summary>
public sealed class GitFixture : IAsyncDisposable
{
    private readonly GitRunner _git = new();
    private readonly string _seed;

    private GitFixture(string root)
    {
        Root = root;
        Origin = Path.Combine(root, "origin.git");
        _seed = Path.Combine(root, "seed");
        WorkspaceRoot = Path.Combine(root, "factory");
        Manager = new WorkspaceManager(new WorkspaceOptions { Root = WorkspaceRoot });
    }

    public string Root { get; }

    /// <summary>The remote URL projects point to (a local path works like any git URL).</summary>
    public string Origin { get; }

    public string WorkspaceRoot { get; }

    public WorkspaceManager Manager { get; }

    public GitRunner Git => _git;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<GitFixture> CreateAsync()
    {
        var fixture = new GitFixture(Path.Combine(Path.GetTempPath(), "factory-ws-" + Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(fixture.Root);
        await fixture._git.RunAsync(fixture.Root, ["init", "--bare", "--quiet", "--initial-branch=main", fixture.Origin], Ct);
        await fixture._git.RunAsync(fixture.Root, ["clone", "--quiet", fixture.Origin, fixture._seed], Ct);
        await fixture._git.RunAsync(fixture._seed, ["checkout", "--quiet", "-b", "main"], Ct);
        await fixture.PushAsync(new Dictionary<string, string>
        {
            ["README.md"] = "# orders-api\n",
            [".gitignore"] = "bin/\n",
        });
        return fixture;
    }

    public WorkspaceRequest Request(long taskId, long projectId = 1, string? baseCommit = null, string branch = "main") =>
        new(projectId, taskId, Origin, branch, baseCommit);

    /// <summary>Commits files to main on the remote and returns the commit.</summary>
    public async Task<string> PushAsync(IReadOnlyDictionary<string, string> files)
    {
        foreach (var (path, content) in files)
        {
            await File.WriteAllTextAsync(Path.Combine(_seed, path), content, Ct);
        }

        await _git.RunAsync(_seed, ["add", "--all"], Ct);
        await _git.RunAsync(_seed, ["-c", "user.name=dev", "-c", "user.email=dev@example.com", "commit", "--quiet", "-m", "change"], Ct);
        await _git.RunAsync(_seed, ["push", "--quiet", "origin", "main"], Ct);
        return await _git.RunAsync(_seed, ["rev-parse", "HEAD"], Ct);
    }

    public Task<string> RunAsync(string directory, params string[] arguments) => _git.RunAsync(directory, arguments, Ct);

    public ValueTask DisposeAsync()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is not worth failing a test for.
        }

        return ValueTask.CompletedTask;
    }
}

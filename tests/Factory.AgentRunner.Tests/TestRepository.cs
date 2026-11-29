using Factory.Workspace;

namespace Factory.AgentRunner.Tests;

/// <summary>A throwaway "remote" repository for agent tests: a bare repository with one commit on main.</summary>
internal static class TestRepository
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<string> CreateOriginAsync(string root, IReadOnlyDictionary<string, string>? files = null)
    {
        var git = new GitRunner();
        var origin = Path.Combine(root, "origin.git");
        var seed = Path.Combine(root, "seed");
        Directory.CreateDirectory(root);
        await git.RunAsync(root, ["init", "--bare", "--quiet", "--initial-branch=main", origin], Ct);
        await git.RunAsync(root, ["clone", "--quiet", origin, seed], Ct);
        await git.RunAsync(seed, ["checkout", "--quiet", "-b", "main"], Ct);
        foreach (var (path, content) in files ?? new Dictionary<string, string> { ["spec.md"] = "# Retries\n" })
        {
            var full = Path.Combine(seed, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content, Ct);
        }

        await git.RunAsync(seed, ["add", "--all"], Ct);
        await git.RunAsync(seed, ["-c", "user.name=dev", "-c", "user.email=dev@example.com", "commit", "--quiet", "-m", "init"], Ct);
        await git.RunAsync(seed, ["push", "--quiet", "origin", "main"], Ct);
        return origin;
    }

    public static void Delete(string root)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is not worth failing a test for.
        }
    }
}

using System.Text.Json;

namespace Factory.Verification;

/// <summary>The restore and build commands of a repository: the profile's, or the ones its stack implies.</summary>
public sealed record BuildPlan(IReadOnlyList<string> Restore, IReadOnlyList<string> Build);

/// <summary>
/// Restore by the lock files (ADR-0011): <c>dotnet restore --locked-mode</c> when the repository has
/// <c>packages.lock.json</c>, <c>npm ci</c>, <c>pnpm install --frozen-lockfile</c>, <c>yarn install --immutable</c>.
/// The profile's <c>environment.restore</c> and <c>environment.build</c> replace what is found.
/// </summary>
public static partial class BuildCommands
{
    private static readonly string[] Skipped = ["bin", "obj", "node_modules", ".git", ".factory-run"];

    public static BuildPlan For(string repository, string? restore, string? build)
    {
        // Only what the profile leaves open is detected: a repository the detection cannot read is fine then.
        var detected = string.IsNullOrWhiteSpace(restore) || string.IsNullOrWhiteSpace(build) ? Detect(repository) : new BuildPlan([], []);
        return new BuildPlan(
            string.IsNullOrWhiteSpace(restore) ? detected.Restore : [restore],
            string.IsNullOrWhiteSpace(build) ? detected.Build : [build]);
    }

    public static BuildPlan Detect(string repository)
    {
        var restore = new List<string>();
        var build = new List<string>();

        var solutions = Directory.EnumerateFiles(repository, "*.sln").Concat(Directory.EnumerateFiles(repository, "*.slnx")).ToList();
        var projects = Directory.EnumerateFiles(repository, "*.csproj").Concat(Directory.EnumerateFiles(repository, "*.fsproj")).ToList();
        var dotnetTargets = solutions.Count > 0 ? solutions : projects;
        if (dotnetTargets.Count > 1)
        {
            throw new EnvironmentException(
                $"The repository root has several solutions or projects ({string.Join(", ", dotnetTargets.Select(Path.GetFileName))}); set environment.restore and environment.build in the profile.");
        }

        if (dotnetTargets.Count == 1)
        {
            var target = Quote(Path.GetFileName(dotnetTargets[0]));
            restore.Add(HasFile(repository, "packages.lock.json") ? $"dotnet restore {target} --locked-mode" : $"dotnet restore {target}");
            build.Add($"dotnet build {target} --no-restore");
        }

        var packageJson = Path.Combine(repository, "package.json");
        if (File.Exists(packageJson))
        {
            var (install, run) = File.Exists(Path.Combine(repository, "pnpm-lock.yaml")) ? ("pnpm install --frozen-lockfile", "pnpm run build")
                : File.Exists(Path.Combine(repository, "yarn.lock")) ? (File.Exists(Path.Combine(repository, ".yarnrc.yml")) ? "yarn install --immutable" : "yarn install --frozen-lockfile", "yarn run build")
                : File.Exists(Path.Combine(repository, "package-lock.json")) ? ("npm ci", "npm run build")
                : ("npm install", "npm run build");
            restore.Add(install);
            if (HasBuildScript(packageJson))
            {
                build.Add(run);
            }
        }

        return new BuildPlan(restore, build);
    }

    private static bool HasFile(string repository, string name)
    {
        var pending = new Stack<string>([repository]);
        while (pending.TryPop(out var directory))
        {
            if (File.Exists(Path.Combine(directory, name)))
            {
                return true;
            }

            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (!Skipped.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase)
                    && !new DirectoryInfo(child).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    pending.Push(child);
                }
            }
        }

        return false;
    }

    private static bool HasBuildScript(string packageJson)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(packageJson));
            return document.RootElement.TryGetProperty("scripts", out var scripts)
                && scripts.ValueKind == JsonValueKind.Object
                && scripts.TryGetProperty("build", out _);
        }
        catch (JsonException e)
        {
            throw new EnvironmentException($"package.json is not valid JSON: {e.Message}", e);
        }
    }

    /// <summary>A file name both shells take literally; any other needs the profile's own command.</summary>
    private static string Quote(string name) => SafeName().IsMatch(name)
        ? name
        : throw new EnvironmentException($"'{name}' has characters a shell would interpret; set environment.restore and environment.build in the profile.");

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial System.Text.RegularExpressions.Regex SafeName();
}

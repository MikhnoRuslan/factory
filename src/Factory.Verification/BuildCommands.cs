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

        if (DotnetTarget(repository) is { } target)
        {
            restore.Add(HasFile(repository, "packages.lock.json") ? $"dotnet restore {target} --locked-mode" : $"dotnet restore {target}");
            build.Add($"dotnet build {target} --no-restore");
        }

        if (NodeManager(repository) is { } manager)
        {
            restore.Add(manager switch
            {
                "pnpm" => "pnpm install --frozen-lockfile",
                "yarn" => File.Exists(Path.Combine(repository, ".yarnrc.yml")) ? "yarn install --immutable" : "yarn install --frozen-lockfile",
                _ => File.Exists(Path.Combine(repository, "package-lock.json")) ? "npm ci" : "npm install",
            });
            if (HasScript(repository, "build"))
            {
                build.Add($"{manager} run build");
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

    /// <summary>The one solution (or, without one, project) at the root, as a command argument; null when there is none.</summary>
    internal static string? DotnetTarget(string repository)
    {
        var solutions = Directory.EnumerateFiles(repository, "*.sln").Concat(Directory.EnumerateFiles(repository, "*.slnx")).ToList();
        var projects = Directory.EnumerateFiles(repository, "*.csproj").Concat(Directory.EnumerateFiles(repository, "*.fsproj")).ToList();
        var targets = solutions.Count > 0 ? solutions : projects;
        return targets.Count switch
        {
            0 => null,
            1 => Quote(Path.GetFileName(targets[0])),
            _ => throw new EnvironmentException(
                $"The repository root has several solutions or projects ({string.Join(", ", targets.Select(Path.GetFileName))}); set the commands in the profile."),
        };
    }

    /// <summary><c>npm</c>, <c>pnpm</c> or <c>yarn</c> by the lock file, for a repository with package.json at the root.</summary>
    internal static string? NodeManager(string repository) =>
        !File.Exists(Path.Combine(repository, "package.json")) ? null
            : File.Exists(Path.Combine(repository, "pnpm-lock.yaml")) ? "pnpm"
            : File.Exists(Path.Combine(repository, "yarn.lock")) ? "yarn"
            : "npm";

    /// <summary>
    /// Whether the repository's tests run on Microsoft.Testing.Platform (<c>global.json</c> <c>test.runner</c>): its
    /// <c>dotnet test</c> takes other options than VSTest's.
    /// </summary>
    internal static bool UsesTestingPlatform(string repository)
    {
        var globalJson = Path.Combine(repository, "global.json");
        try
        {
            using var document = JsonDocument.Parse(File.Exists(globalJson) ? File.ReadAllText(globalJson) : "{}");
            return document.RootElement.TryGetProperty("test", out var test)
                && test.ValueKind == JsonValueKind.Object
                && test.TryGetProperty("runner", out var runner)
                && runner.GetString() == "Microsoft.Testing.Platform";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool HasScript(string repository, string script)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repository, "package.json")));
            return document.RootElement.TryGetProperty("scripts", out var scripts)
                && scripts.ValueKind == JsonValueKind.Object
                && scripts.TryGetProperty(script, out _);
        }
        catch (JsonException e)
        {
            throw new EnvironmentException($"package.json is not valid JSON: {e.Message}", e);
        }
    }

    /// <summary>A file name both shells take literally; any other needs the profile's own command.</summary>
    private static string Quote(string name) => SafeName().IsMatch(name)
        ? name
        : throw new EnvironmentException($"'{name}' has characters a shell would interpret; set the commands in the profile.");

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial System.Text.RegularExpressions.Regex SafeName();
}

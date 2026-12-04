using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Factory.Domain.Profiles;
using Factory.Domain.Variables;
using Factory.Workspace;

namespace Factory.Verification.Gates;

/// <summary>A vulnerable NuGet package as <c>dotnet list package --vulnerable</c> reports it.</summary>
/// <param name="Transitive">Only ever reached through other packages, in every project that has it.</param>
public sealed record DotnetVulnerability(string Package, string Version, Severity Severity, string Advisory, bool Transitive)
{
    /// <summary>What the base commit is compared by: the package and the advisory, not the version (as for OSV-Scanner).</summary>
    public string Key => Package.ToLowerInvariant() + " " + Advisory;
}

/// <summary>The vulnerable packages of a restored .NET repository and the sources NuGet asked about them.</summary>
public sealed record DotnetScaReport(IReadOnlyList<DotnetVulnerability> Vulnerabilities, IReadOnlyList<string> Sources, int Projects, TimeSpan Took)
{
    /// <summary>
    /// None of the sources is nuget.org: a private feed alone usually has no vulnerability data, and the command then
    /// finds nothing without saying so.
    /// </summary>
    public bool WithoutNugetOrg => !Sources.Any(s =>
        Uri.TryCreate(s, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("nuget.org", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".nuget.org", StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// SCA of a .NET repository (T-042): <c>dotnet list package --vulnerable --include-transitive --format json</c> after
/// restore. It reads the restore's assets, so it sees transitive packages and needs no lock file, which OSV-Scanner
/// needs; the data is the GitHub Advisory Database through the vulnerability source of nuget.org. It runs on the task's
/// worktree and on the base commit with the baseline, and only what the task brought blocks: a new high or critical
/// vulnerability when the task changed what decides the packages (<see cref="IsNuGetFile"/>). One that appeared without
/// such a change was published after the baseline was taken and is only reported.
/// </summary>
public sealed class DotnetSca(VerificationOptions options)
{
    private static readonly string[] Skipped = ["bin", "obj", "node_modules", ".git", ".factory-run"];

    private static readonly string[] ProjectExtensions = [".csproj", ".fsproj", ".vbproj"];

    /// <summary>Files that decide which NuGet packages and versions restore picks.</summary>
    private static readonly HashSet<string> NuGetFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Directory.Packages.props", "Directory.Build.props", "Directory.Build.targets", "packages.lock.json", "nuget.config", "packages.config",
    };

    /// <summary>
    /// Files OSV-Scanner reads for NuGet that the command covers in a .NET repository, so OSV-Scanner does not repeat
    /// them. Not <c>packages.config</c>: the command does not read projects that still use it.
    /// </summary>
    private static readonly HashSet<string> NuGetLockFiles = new(StringComparer.OrdinalIgnoreCase) { "packages.lock.json", "deps.json" };

    /// <summary>The repository is a .NET one: a solution or a project file in it.</summary>
    public static bool Applies(string checkout) => Targets(checkout).Count > 0;

    /// <summary>
    /// What the command runs on: the solutions at the root, else the projects there, else every project file in the
    /// repository (a repository whose projects sit in folders, with the restore command in the profile).
    /// </summary>
    public static IReadOnlyList<string> Targets(string checkout)
    {
        if (!Directory.Exists(checkout))
        {
            return [];
        }

        var solutions = Directory.EnumerateFiles(checkout, "*.sln").Concat(Directory.EnumerateFiles(checkout, "*.slnx")).ToList();
        if (solutions.Count > 0)
        {
            return [.. solutions.Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)];
        }

        var root = Directory.EnumerateFiles(checkout).Where(IsProject).ToList();
        if (root.Count > 0)
        {
            return [.. root.Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)];
        }

        var projects = new List<string>();
        var pending = new Stack<string>(Directory.EnumerateDirectories(checkout).Where(Walked));
        while (pending.TryPop(out var directory))
        {
            projects.AddRange(Directory.EnumerateFiles(directory).Where(IsProject));
            foreach (var child in Directory.EnumerateDirectories(directory).Where(Walked))
            {
                pending.Push(child);
            }
        }

        return [.. projects.Select(p => Path.GetRelativePath(checkout, p).Replace('\\', '/')).Order(StringComparer.Ordinal)];
    }

    private static bool IsProject(string path) => ProjectExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static bool Walked(string directory) =>
        !Skipped.Contains(Path.GetFileName(directory), StringComparer.OrdinalIgnoreCase)
        && !new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>A change to this file can change the NuGet packages restore picks, transitive ones included.</summary>
    public static bool IsNuGetFile(string path)
    {
        var name = Path.GetFileName(path);
        return NuGetFiles.Contains(name) || IsProject(name);
    }

    /// <summary>A NuGet lock file OSV-Scanner would read: in a .NET repository the command covers it.</summary>
    public static bool IsNuGetLockFile(string path) => NuGetLockFiles.Contains(Path.GetFileName(path));

    /// <summary>
    /// Runs the command on every <see cref="Targets"/> of the restored <paramref name="folder"/> with the project's
    /// variables (a private feed's credentials). Throws <see cref="ScannerException"/> when it cannot tell: no network,
    /// a source that does not answer, a project restore could not read. <paramref name="secrets"/> are masked in its message.
    /// </summary>
    /// <remarks>
    /// <c>--no-restore</c>: the command reads what the environment's restore produced, with the profile's restore
    /// options, and does not resolve the packages again on its own (.NET 10 restores implicitly otherwise). A project
    /// that restore left without assets is a problem in the report, so the gate cannot run rather than miss it.
    /// </remarks>
    public async Task<DotnetScaReport> RunAsync(
        string folder, IReadOnlyDictionary<string, string?> variables, IReadOnlyCollection<string>? secrets, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        var reports = new List<DotnetScaReport>();
        foreach (var target in Targets(folder))
        {
            var output = new StringBuilder();
            var outcome = await ProcessRunner.RunAsync(
                new ProcessSpec("dotnet", ["list", target, "package", "--vulnerable", "--include-transitive", "--no-restore", "--format", "json"], folder, null,
                    options.RestoreTimeout, FactorySecrets.Remove(new Dictionary<string, string?>(variables))),
                line => output.Append(line).Append('\n'),
                cancellationToken);
            if (outcome.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            // Masked before anything is cut to its end: a secret is never split by the cut.
            var stderr = ProjectVariables.Mask(outcome.Stderr, secrets);
            if (outcome.NotStarted || outcome.TimedOut)
            {
                throw new ScannerException($"dotnet list package {(outcome.NotStarted ? "did not start" : "timed out")} on {target}: {Tail(stderr)}");
            }

            var json = ProjectVariables.Mask(output.ToString(), secrets);
            if (outcome.ExitCode != 0)
            {
                // Problems in the JSON say why (restore failed, no assets file); without them stderr does (a source
                // that does not answer, no network). Either way the command could not tell.
                if (json.Contains('{', StringComparison.Ordinal))
                {
                    _ = Parse(json);
                }

                throw new ScannerException($"dotnet list package exited with {outcome.ExitCode} on {target}: {Tail(stderr + json)}");
            }

            reports.Add(Parse(json));
        }

        return new DotnetScaReport(
            [.. reports.SelectMany(r => r.Vulnerabilities).GroupBy(v => (v.Key, v.Version)).Select(g => g.First() with { Transitive = g.All(v => v.Transitive) })],
            [.. reports.SelectMany(r => r.Sources).Distinct(StringComparer.OrdinalIgnoreCase)],
            reports.Sum(r => r.Projects),
            watch.Elapsed);
    }

    /// <summary>
    /// Reads the command's JSON (format version 1): per project and framework the top-level and transitive packages with
    /// their advisories. A problem of level error (restore failed, no assets file) means the command could not tell.
    /// The same package, version and advisory in several projects or frameworks is one vulnerability; it is transitive
    /// only when no project references it directly.
    /// </summary>
    public static DotnetScaReport Parse(string output)
    {
        // Anything printed before the report (restore's own lines) is not part of it.
        var start = output.IndexOf('{', StringComparison.Ordinal);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(start < 0 ? output : output[start..]);
        }
        catch (JsonException e)
        {
            throw new ScannerException($"dotnet list package gave no JSON report: {e.Message} {Tail(output)}");
        }

        using (document)
        {
            var root = document.RootElement;
            var errors = Array(root, "problems").Where(p => Text(p, "level") == "error").Select(p => Text(p, "text") ?? "").ToList();
            if (errors.Count > 0)
            {
                throw new ScannerException("dotnet list package could not read the packages: " + Tail(string.Join(" ", errors)));
            }

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Array)
            {
                throw new ScannerException("dotnet list package gave a report without projects: " + Tail(output));
            }

            var found = new List<DotnetVulnerability>();
            foreach (var project in projects.EnumerateArray())
            {
                foreach (var framework in Array(project, "frameworks"))
                {
                    foreach (var (list, transitive) in new[] { ("topLevelPackages", false), ("transitivePackages", true) })
                    {
                        foreach (var package in Array(framework, list))
                        {
                            var id = Text(package, "id") ?? "";
                            var version = Text(package, "resolvedVersion") ?? "";
                            foreach (var vulnerability in Array(package, "vulnerabilities"))
                            {
                                found.Add(new DotnetVulnerability(id, version, SeverityOf(Text(vulnerability, "severity")),
                                    Text(vulnerability, "advisoryurl") ?? "", transitive));
                            }
                        }
                    }
                }
            }

            var merged = found.GroupBy(v => (v.Key, v.Version)).Select(g => g.First() with { Transitive = g.All(v => v.Transitive) }).ToList();
            var sources = Array(root, "sources").Select(s => s.ValueKind == JsonValueKind.String ? s.GetString() : null).OfType<string>().ToList();
            return new DotnetScaReport(merged, sources, projects.GetArrayLength(), TimeSpan.Zero);
        }
    }

    /// <summary>
    /// The findings of the task's worktree against the base commit's vulnerabilities (<paramref name="known"/>, keys of
    /// <see cref="DotnetVulnerability.Key"/>; null when the base gave none). A vulnerability the base had is reported as
    /// known. A new high or critical one blocks when the task changed the NuGet files; without such a change it was
    /// published after the baseline and is only reported. Without a list of the base (its restore failed) nothing
    /// blocks: the task would be blamed for what the base may already have had.
    /// </summary>
    public static List<SecurityFinding> Findings(DotnetScaReport head, IReadOnlyCollection<string>? known, bool nugetChanged)
    {
        var before = (known ?? []).ToHashSet(StringComparer.Ordinal);
        return [.. head.Vulnerabilities
            .OrderBy(v => v.Package, StringComparer.OrdinalIgnoreCase)
            .Select(v =>
            {
                var old = before.Contains(v.Key);
                var rule = AdvisoryId(v.Advisory);
                var message = (v.Transitive ? "Transitive package; advisory " : "Advisory ") + v.Advisory
                    + (old ? "" : known is null ? " (the base commit gave no list to compare with)"
                        : nugetChanged ? "" : " (not on the base commit, but the task changed no NuGet files: published since the baseline)");
                return new SecurityFinding(rule, v.Severity, message, Package: $"NuGet/{v.Package}@{v.Version}",
                    Blocking: !old && known is not null && nugetChanged && v.Severity >= Severity.High, Known: old);
            })];
    }

    /// <summary>The SCA gate of a .NET repository; the OSV-Scanner result for other ecosystems is folded in when there is one.</summary>
    public static GateResult Gate(DotnetScaReport head, IReadOnlyCollection<string>? known, bool nugetChanged, GateResult? osv)
    {
        var findings = Findings(head, known, nugetChanged);
        var fresh = findings.Count(f => !f.Known);
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"dotnet list package: {head.Projects} projects; {fresh} new vulnerabilities, {findings.Count(f => f.Blocking)} blocking (high, critical); {findings.Count(f => f.Known)} from before.");
        if (known is null)
        {
            summary += " The base commit gave no list to compare with (its restore failed): nothing blocks.";
        }
        else if (fresh > 0 && !nugetChanged)
        {
            summary += " The task changed no NuGet files: new ones were published since the baseline and do not block.";
        }

        if (head.WithoutNugetOrg)
        {
            summary += " No source is nuget.org: vulnerability data may be missing.";
        }

        var took = head.Took;
        if (osv is not null && osv.Status != GateStatus.Skipped)
        {
            findings.AddRange(osv.Findings ?? []);
            summary += " Other ecosystems (OSV-Scanner): " + osv.Summary;
            took += osv.Duration;
        }

        return SecurityScanners.Result(GateKind.Sca, findings.Any(f => f.Blocking) ? GateStatus.Failed : GateStatus.Passed, summary, findings, took);
    }

    /// <summary>The advisory's id (<c>GHSA-…</c>) from its URL; the URL itself when it has none.</summary>
    public static string AdvisoryId(string advisory)
    {
        var last = advisory.TrimEnd('/');
        var slash = last.LastIndexOf('/');
        return slash >= 0 && slash < last.Length - 1 ? last[(slash + 1)..] : advisory.Length > 0 ? advisory : "vulnerability";
    }

    /// <summary>NuGet's severity words; an unknown one is medium (reported, it does not block on its own).</summary>
    private static Severity SeverityOf(string? severity) => severity?.ToUpperInvariant() switch
    {
        "CRITICAL" => Severity.Critical,
        "HIGH" => Severity.High,
        "LOW" => Severity.Low,
        _ => Severity.Medium,
    };

    private static JsonElement[] Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray()]
            : [];

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Tail(string text) => text.Length > 2000 ? "…" + text[^2000..] : text;
}

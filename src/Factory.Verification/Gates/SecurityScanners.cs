using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Domain.Profiles;
using Factory.Workspace;

namespace Factory.Verification.Gates;

/// <summary>
/// A finding of a security gate. <paramref name="Blocking"/> findings fail the gate; <paramref name="Known"/> ones were on
/// the base commit already and are only reported (ADR-0011).
/// </summary>
/// <param name="Path">Repository path, forward slashes; null for a finding about a package.</param>
public sealed record SecurityFinding(
    string Rule,
    Severity Severity,
    string Message,
    string? Path = null,
    int? Line = null,
    string? Package = null,
    bool Blocking = false,
    bool Known = false)
{
    /// <summary>One line for failure lists and the pull request: severity, rule, where.</summary>
    public string Label
    {
        get
        {
            var at = Path is null ? Package : Line is { } line ? string.Create(CultureInfo.InvariantCulture, $"{Path}:{line}") : Path;
            return $"{Severity.ToString().ToLowerInvariant()} {Rule}{(at is null ? "" : " at " + at)}";
        }
    }
}

/// <summary>The scanners' images and settings (T-017); pinned, so a gate's result does not change with a new image.</summary>
public sealed record ScannerOptions
{
    public string Semgrep { get; init; } = "docker.io/semgrep/semgrep:1.140.0";

    /// <summary>Semgrep rules; the registry's default set needs network access.</summary>
    public string SemgrepConfig { get; init; } = "p/default";

    public string Gitleaks { get; init; } = "docker.io/zricethezav/gitleaks:v8.24.0";

    public string OsvScanner { get; init; } = "ghcr.io/google/osv-scanner:v2.2.2";

    /// <summary>One scanner run, pulling its image included.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Changed files larger than this are not scanned (generated bundles, data).</summary>
    public long MaxFileBytes { get; init; } = 2 * 1024 * 1024;
}

/// <summary>The security gates of acceptance: what the acceptance step runs after the test gates.</summary>
public interface ISecurityScanners
{
    /// <summary>
    /// The SAST, SCA, secrets and policies gates of the change from <paramref name="baseCommit"/> to the worktree's HEAD.
    /// Throws <see cref="ScannerException"/> when a scanner cannot run.
    /// </summary>
    Task<IReadOnlyList<GateResult>> RunAsync(TaskWorkspace workspace, string baseCommit, SecurityGates settings, CancellationToken cancellationToken = default);
}

/// <summary>A scanner could not run (image, network, crash): not something a fix of the code can change.</summary>
public sealed class ScannerException(string message) : Exception(message);

/// <summary>
/// The security gates of acceptance (ADR-0011, T-017), all by tools in containers, no agent: SAST (Semgrep), secrets
/// (gitleaks), vulnerable dependencies and their licenses (OSV-Scanner; NuGet vulnerabilities of a .NET repository are
/// <see cref="DotnetSca"/>'s, after restore), and the project's forbidden paths. Only what
/// the task brought blocks: findings on added lines, vulnerabilities and license violations the base commit does not
/// have, forbidden paths the task touched. The security review agent runs after acceptance as its own step.
/// </summary>
/// <remarks>
/// Scanners see a copy of the changed files, not the worktree: a task's worktree is a git worktree whose
/// <c>.git</c> points outside of what a container sees, and scanning only the change keeps the gates fast. Lock files
/// are compared with their version on the base commit.
/// </remarks>
public sealed partial class SecurityScanners(VerificationOptions options, WorkspaceManager workspaces) : ISecurityScanners
{
    /// <summary>Dependency files OSV-Scanner reads (lock files and manifests with exact versions).</summary>
    private static readonly HashSet<string> DependencyFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml", "bun.lock", "packages.lock.json",
        "go.mod", "Cargo.lock", "poetry.lock", "Pipfile.lock", "uv.lock", "pdm.lock", "pom.xml", "gradle.lockfile",
        "buildscript-gradle.lockfile", "Gemfile.lock", "gems.locked", "composer.lock", "pubspec.lock", "mix.lock",
        "conan.lock", "renv.lock", "deps.json", "packages.config",
    };

    /// <summary>
    /// The scanners' own configuration and ignore files: a task must not decide how its change is scanned, so they are
    /// never in the copy (the files themselves are still scanned by the others' rules and the review sees them).
    /// </summary>
    private static readonly HashSet<string> ScannerConfigFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitleaks.toml", ".gitleaksignore", "gitleaks.toml", ".semgrepignore", ".semgrep.yml", ".semgrep.yaml", "osv-scanner.toml",
    };

    private ScannerOptions Scanners => options.Scanners;

    public async Task<IReadOnlyList<GateResult>> RunAsync(
        TaskWorkspace workspace, string baseCommit, SecurityGates settings, CancellationToken cancellationToken = default)
    {
        var diff = await workspaces.DiffAsync(workspace, baseCommit, null, 0, cancellationToken);
        var added = DiffCoverage.ParseUnifiedDiff(diff);
        var changed = await workspaces.ChangedFilesAsync(workspace, baseCommit, cancellationToken);
        var touched = await workspaces.TouchedPathsAsync(workspace, baseCommit, cancellationToken);

        var scratch = Path.Combine(Path.GetTempPath(), "factory-scan-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            var head = Path.Combine(scratch, "head");
            List<string> copied = CopyChanged(workspace.Path, changed, head);

            var results = new List<GateResult>
            {
                await GateAsync(GateKind.Sast, settings.Sast.Enabled, () => SastAsync(head, copied, added, cancellationToken)),
                await GateAsync(GateKind.Secrets, settings.Secrets.Enabled, () => SecretsAsync(head, copied, added, cancellationToken)),
            };

            // In a .NET repository dotnet list package finds the NuGet vulnerabilities (T-042, DotnetSca, after restore):
            // OSV-Scanner reads NuGet lock files only for licenses then, and its NuGet vulnerabilities are not repeated.
            var licenses = settings.Policies.Enabled && settings.Policies.AllowedLicenses.Count > 0;
            var dotnet = settings.Sca.Enabled && DotnetSca.Applies(workspace.Path);
            bool Scanned(string path) => IsDependencyFile(path) && (!dotnet || licenses || !DotnetSca.IsNuGetLockFile(path));
            var dependencies = changed.Where(Scanned).ToList();
            // The base side reads every dependency file the task touched, so a moved lock file brings its old advisories along.
            var before = touched.Where(Scanned).ToList();
            var scan = dependencies.Count > 0 && (settings.Sca.Enabled || licenses)
                ? await DependenciesAsync(workspace, baseCommit, dependencies, before, scratch, settings.Policies.AllowedLicenses, dotnet, cancellationToken)
                : null;
            results.Add(await GateAsync(GateKind.Sca, settings.Sca.Enabled, () => Task.FromResult(Sca(scan, dependencies.Count))));
            results.Add(await GateAsync(GateKind.Policies, settings.Policies.Enabled,
                () => Task.FromResult(Policies(touched, settings.Policies, scan))));
            return results;
        }
        finally
        {
            TryDelete(scratch);
        }
    }

    /// <summary>
    /// A repository path matches a forbidden-path pattern, read like a <c>.gitignore</c> line: <c>*</c> within a folder,
    /// <c>**</c> across folders, a trailing <c>/</c> for a whole folder; a pattern with no other slash matches at any
    /// depth, a leading <c>/</c> only from the root.
    /// </summary>
    public static bool Matches(string path, string pattern)
    {
        var trimmed = pattern.Trim().Replace('\\', '/');
        var glob = trimmed.TrimStart('/');
        if (glob.Length == 0)
        {
            return false;
        }

        var anywhere = !trimmed.StartsWith('/') && !glob.TrimEnd('/').Contains('/', StringComparison.Ordinal);
        if (glob.EndsWith('/'))
        {
            glob += "**";
        }

        var regex = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                // "**/" matches no folder too; a trailing "**" matches everything below.
                var slash = i + 2 < glob.Length && glob[i + 2] == '/';
                regex.Append(slash ? "(?:.*/)?" : ".*");
                i += slash ? 2 : 1;
            }
            else if (c == '[' && glob.IndexOf(']', i + 2) is var close and > 0)
            {
                // A character class: [12], [a-z], [!x] (negated, as in git).
                var set = glob[(i + 1)..close];
                var negated = set.StartsWith('!') || set.StartsWith('^');
                var members = Regex.Escape(negated ? set[1..] : set).Replace("\\-", "-", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);
                regex.Append(negated ? $"[^/{members}]" : $"[{members}]");
                i = close;
            }
            else
            {
                regex.Append(c switch { '*' => "[^/]*", '?' => "[^/]", _ => Regex.Escape(c.ToString()) });
            }
        }

        var body = regex.ToString()[1..];
        var full = anywhere ? $"^(?:.*/)?{body}(?:/.*)?$" : $"^{body}(?:/.*)?$";
        return Regex.IsMatch(path.Replace('\\', '/'), full, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    private static async Task<GateResult> GateAsync(GateKind kind, bool enabled, Func<Task<(string Summary, List<SecurityFinding> Findings, TimeSpan Took)>> run)
    {
        if (!enabled)
        {
            return Result(kind, GateStatus.Skipped, "Turned off in the profile.", [], TimeSpan.Zero);
        }

        var (summary, findings, took) = await run();
        var status = findings.Any(f => f.Blocking) ? GateStatus.Failed : GateStatus.Passed;
        return Result(kind, status, summary, findings, took);
    }

    internal static GateResult Result(GateKind kind, GateStatus status, string summary, List<SecurityFinding> findings, TimeSpan took)
    {
        var ordered = findings.OrderByDescending(f => f.Blocking).ThenByDescending(f => f.Severity).ThenBy(f => f.Path, StringComparer.Ordinal)
            .ThenBy(f => f.Line).ToList();
        return new GateResult(kind, status, null, took, summary,
            [.. ordered.Select(f => f.Label)],
            [.. ordered.Where(f => f.Blocking).Select(f => f.Label)],
            [.. ordered.Where(f => f.Known).Select(f => f.Label)],
            [],
            Findings: ordered);
    }

    private async Task<(string, List<SecurityFinding>, TimeSpan)> SastAsync(
        string head, List<string> files, Dictionary<string, SortedSet<int>> added, CancellationToken cancellationToken)
    {
        if (files.Count == 0)
        {
            return ("No changed files to scan.", [], TimeSpan.Zero);
        }

        var watch = Stopwatch.StartNew();
        var output = await RunScannerAsync(Scanners.Semgrep, head,
            // nosemgrep comments are the task's own say: they do not count here.
            ["semgrep", "scan", "--config", Scanners.SemgrepConfig, "--json", "--quiet", "--metrics", "off", "--disable-version-check", "--disable-nosem", "/src"],
            [0], ["SEMGREP_SEND_METRICS=off"], cancellationToken);

        var findings = new List<SecurityFinding>();
        var elsewhere = 0;
        using var document = Parse(output, "semgrep");
        foreach (var result in Array(document.RootElement, "results"))
        {
            var path = Relative(Text(result, "path"));
            var line = LineOf(result, "start");
            var end = Math.Max(line, LineOf(result, "end"));
            var extra = result.TryGetProperty("extra", out var e) ? e : default;
            var severity = Text(extra, "severity") switch
            {
                "ERROR" => Severity.High,
                "WARNING" => Severity.Medium,
                _ => Severity.Low,
            };

            // Lines the task did not write are the code it found; the review agent still sees the whole files. A finding
            // that spans lines is the task's when it changed any of them.
            if (!Touches(added, path, line, end))
            {
                elsewhere++;
                continue;
            }

            findings.Add(new SecurityFinding(Text(result, "check_id") ?? "semgrep", severity, OneLine(Text(extra, "message")), path, line,
                Blocking: severity >= Severity.High));
        }

        // Files Semgrep could not analyse (a parse error, a timeout) are not proof of safety: the summary says how many.
        var errors = Array(document.RootElement, "errors").Length;
        var blocking = findings.Count(f => f.Blocking);
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"{findings.Count} on changed lines, {blocking} blocking (high); {elsewhere} on lines the task did not change.")
            + (errors > 0 ? string.Create(CultureInfo.InvariantCulture, $" {errors} scan errors (files Semgrep could not fully analyse).") : "");
        return (summary, findings, watch.Elapsed);
    }

    private async Task<(string, List<SecurityFinding>, TimeSpan)> SecretsAsync(
        string head, List<string> files, Dictionary<string, SortedSet<int>> added, CancellationToken cancellationToken)
    {
        if (files.Count == 0)
        {
            return ("No changed files to scan.", [], TimeSpan.Zero);
        }

        var watch = Stopwatch.StartNew();
        var output = await RunScannerAsync(Scanners.Gitleaks, head,
            // gitleaks:allow comments are the task's own say: they do not count here.
            ["dir", "/src", "--redact", "--report-format", "json", "--report-path", "-", "--no-banner", "--exit-code", "0", "--log-level", "error",
                "--ignore-gitleaks-allow"],
            [0], [], cancellationToken);

        var findings = new List<SecurityFinding>();
        using var document = Parse(output.Length == 0 ? "[]" : output, "gitleaks");
        foreach (var leak in document.RootElement.EnumerateArray())
        {
            var path = Relative(Text(leak, "File"));
            var line = leak.TryGetProperty("StartLine", out var l) ? l.GetInt32() : 0;
            var end = leak.TryGetProperty("EndLine", out var el) && el.TryGetInt32(out var last) ? Math.Max(line, last) : line;
            // A secret on lines the task did not write was in the repository before; it is reported, the task is not blamed.
            var mine = Touches(added, path, line, end);
            findings.Add(new SecurityFinding(Text(leak, "RuleID") ?? "secret", Severity.High, OneLine(Text(leak, "Description")), path, line,
                Blocking: mine, Known: !mine));
        }

        var blocking = findings.Count(f => f.Blocking);
        return (string.Create(CultureInfo.InvariantCulture, $"{blocking} secrets in the change; {findings.Count - blocking} in changed files from before."), findings, watch.Elapsed);
    }

    private sealed record DependencyScan(List<SecurityFinding> Vulnerabilities, List<SecurityFinding> Licenses, TimeSpan Took);

    private async Task<DependencyScan> DependenciesAsync(
        TaskWorkspace workspace, string baseCommit, IReadOnlyList<string> files, IReadOnlyList<string> baseFiles, string scratch,
        IReadOnlyList<string> allowedLicenses, bool withoutNuGet, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var head = Path.Combine(scratch, "deps-head");
        var before = Path.Combine(scratch, "deps-base");
        var copied = CopyChanged(workspace.Path, files, head);
        foreach (var file in baseFiles)
        {
            if (await workspaces.ReadAtAsync(workspace, baseCommit, file, cancellationToken) is { } old)
            {
                Write(before, file, old);
            }
        }

        var now = copied.Count > 0 ? await OsvAsync(head, allowedLicenses, cancellationToken) : new OsvResult([], [], NothingRead: true);
        var then = Directory.Exists(before) ? await OsvAsync(before, allowedLicenses, cancellationToken) : new OsvResult([], []);
        var unread = now.NothingRead
            ? new List<SecurityFinding>
            {
                // A dependency file the scanner cannot read hides whatever it brings: the task must leave it readable.
                new("unreadable_dependencies", Severity.High, "OSV-Scanner could read no packages from the changed dependency files.",
                    string.Join(", ", files), Blocking: true),
            }
            : [];

        // A vulnerability the base commit already had in the same package is not the task's, even at another version.
        var known = then.Vulnerabilities.Select(v => (v.Ecosystem, v.Name, v.Id)).ToHashSet();
        var vulnerabilities = now.Vulnerabilities
            // dotnet list package already reported these, except for projects on packages.config, which it does not read.
            .Where(v => !withoutNuGet || !v.Ecosystem.Equals("NuGet", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(v.Source).Equals("packages.config", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(v => (v.Ecosystem, v.Name, v.Id))
            .Select(v =>
            {
                var old = known.Contains((v.Ecosystem, v.Name, v.Id));
                return new SecurityFinding(v.Id, v.Severity, v.Summary, Package: $"{v.Ecosystem}/{v.Name}@{v.Version}",
                    Blocking: !old && v.Severity >= Severity.High, Known: old);
            })
            .ToList();
        vulnerabilities.AddRange(unread);

        // A package that moves from one disallowed license to another is a new violation.
        var licensed = then.LicenseViolations.Select(v => (v.Ecosystem, v.Name, v.Licenses)).ToHashSet();
        var licenses = now.LicenseViolations
            .DistinctBy(v => (v.Ecosystem, v.Name, v.Licenses))
            .Select(v =>
            {
                var old = licensed.Contains((v.Ecosystem, v.Name, v.Licenses));
                return new SecurityFinding("license", Severity.High, $"License {v.Licenses} is not allowed by the profile.",
                    Package: $"{v.Ecosystem}/{v.Name}@{v.Version}", Blocking: !old, Known: old);
            })
            .ToList();
        return new DependencyScan(vulnerabilities, licenses, watch.Elapsed);
    }

    private static (string, List<SecurityFinding>, TimeSpan) Sca(DependencyScan? scan, int files)
    {
        if (scan is null)
        {
            return ("The task changed no dependency files.", [], TimeSpan.Zero);
        }

        var found = scan.Vulnerabilities;
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"{files} dependency files; {found.Count(f => !f.Known)} new vulnerabilities, {found.Count(f => f.Blocking)} blocking (high, critical); {found.Count(f => f.Known)} from before.");
        return (summary, found, scan.Took);
    }

    private static (string, List<SecurityFinding>, TimeSpan) Policies(IReadOnlyList<string> touched, PoliciesSettings settings, DependencyScan? scan)
    {
        var findings = new List<SecurityFinding>();
        foreach (var path in touched)
        {
            if (settings.ForbiddenPaths.FirstOrDefault(p => Matches(path, p)) is { } pattern)
            {
                findings.Add(new SecurityFinding("forbidden_path", Severity.High, $"The profile forbids changes under '{pattern}'.", path, Blocking: true));
            }
        }

        if (settings.AllowedLicenses.Count > 0 && scan is not null)
        {
            findings.AddRange(scan.Licenses);
        }

        var paths = findings.Count(f => f.Rule == "forbidden_path");
        var licenses = findings.Count(f => f.Rule == "license" && f.Blocking);
        var summary = settings.AllowedLicenses.Count == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{paths} forbidden paths touched; no license list in the profile.")
            : string.Create(CultureInfo.InvariantCulture, $"{paths} forbidden paths touched, {licenses} new packages with a license the profile does not allow.");
        return (summary, findings, scan?.Took ?? TimeSpan.Zero);
    }

    /// <param name="Source">The dependency file it was read from.</param>
    private sealed record OsvPackage(string Ecosystem, string Name, string Version, string Id, Severity Severity, string Summary, string Source);

    private sealed record OsvLicense(string Ecosystem, string Name, string Version, string Licenses);

    /// <param name="NothingRead">OSV-Scanner found no package source it could read (exit code 128).</param>
    private sealed record OsvResult(List<OsvPackage> Vulnerabilities, List<OsvLicense> LicenseViolations, bool NothingRead = false);

    private async Task<OsvResult> OsvAsync(string folder, IReadOnlyList<string> allowedLicenses, CancellationToken cancellationToken)
    {
        List<string> arguments = ["scan", "source", "-r", "/src", "--format", "json"];
        if (allowedLicenses.Count > 0)
        {
            arguments.Add("--licenses=" + string.Join(',', allowedLicenses));
        }

        // 1: vulnerabilities or license violations found; 128: no package source it can read.
        var (output, code) = await RunScannerWithCodeAsync(Scanners.OsvScanner, folder, arguments, [0, 1, 128], [], cancellationToken);
        if (code == 128 || string.IsNullOrWhiteSpace(output))
        {
            return new OsvResult([], [], NothingRead: code == 128);
        }

        var vulnerabilities = new List<OsvPackage>();
        var licenses = new List<OsvLicense>();
        using var document = Parse(output, "osv-scanner");
        foreach (var result in Array(document.RootElement, "results"))
        {
            var source = result.TryGetProperty("source", out var s) ? Text(s, "path") ?? "" : "";
            foreach (var entry in Array(result, "packages"))
            {
                var package = entry.TryGetProperty("package", out var p) ? p : default;
                var (ecosystem, name, version) = (Text(package, "ecosystem") ?? "", Text(package, "name") ?? "", Text(package, "version") ?? "");
                var groups = Array(entry, "groups").ToList();
                foreach (var vulnerability in Array(entry, "vulnerabilities"))
                {
                    var id = Text(vulnerability, "id") ?? "";
                    var group = groups.FirstOrDefault(g => Array(g, "ids").Any(i => i.GetString() == id));
                    vulnerabilities.Add(new OsvPackage(ecosystem, name, version, id, SeverityOf(vulnerability, group),
                        OneLine(Text(vulnerability, "summary") ?? id), source));
                }

                var violations = Array(entry, "license_violations").Select(v => v.GetString()).OfType<string>().ToList();
                if (violations.Count > 0)
                {
                    licenses.Add(new OsvLicense(ecosystem, name, version, string.Join(", ", violations)));
                }
            }
        }

        return new OsvResult(vulnerabilities, licenses);
    }

    /// <summary>The advisory's own rating, else the CVSS score of its group (9+ critical, 7+ high, 4+ medium).</summary>
    private static Severity SeverityOf(JsonElement vulnerability, JsonElement group)
    {
        var rated = vulnerability.TryGetProperty("database_specific", out var specific) ? Text(specific, "severity") : null;
        switch (rated?.ToUpperInvariant())
        {
            case "CRITICAL": return Severity.Critical;
            case "HIGH": return Severity.High;
            case "MODERATE" or "MEDIUM": return Severity.Medium;
            case "LOW": return Severity.Low;
        }

        if (group.ValueKind == JsonValueKind.Object
            && double.TryParse(Text(group, "max_severity"), NumberStyles.Float, CultureInfo.InvariantCulture, out var score))
        {
            return score >= 9 ? Severity.Critical : score >= 7 ? Severity.High : score >= 4 ? Severity.Medium : Severity.Low;
        }

        // Unrated: reported, and the review agent weighs it; it does not block on its own.
        return Severity.Medium;
    }

    private async Task<string> RunScannerAsync(
        string image, string folder, IReadOnlyList<string> command, int[] okExitCodes, IReadOnlyList<string> environment, CancellationToken cancellationToken) =>
        (await RunScannerWithCodeAsync(image, folder, command, okExitCodes, environment, cancellationToken)).Output;

    private async Task<(string Output, int ExitCode)> RunScannerWithCodeAsync(
        string image, string folder, IReadOnlyList<string> command, int[] okExitCodes, IReadOnlyList<string> environment, CancellationToken cancellationToken)
    {
        // Named, so a scanner the CLI stopped waiting for (timeout, cancel) can be removed: on a remote engine killing
        // the CLI does not stop the container.
        var name = $"factory-scan-{options.Instance}-{Guid.NewGuid().ToString("N")[..10]}";
        List<string> arguments =
        [
            "run", "--rm", "--name", name, "--label", $"{TestServices.InstanceLabel}={options.Instance}",
            "-v", $"{folder}:/src:ro",
        ];
        foreach (var variable in environment)
        {
            arguments.AddRange(["-e", variable]);
        }

        arguments.Add(image);
        arguments.AddRange(command);

        var output = new StringBuilder();
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec(options.ContainerCommand, arguments, folder, null, Scanners.Timeout, FactorySecrets.Remove(new Dictionary<string, string?>())),
            line => output.Append(line).Append('\n'),
            cancellationToken);
        if (outcome.Cancelled || outcome.TimedOut)
        {
            await RemoveAsync(name);
        }

        if (outcome.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (outcome.NotStarted || outcome.TimedOut || outcome.ExitCode is not { } code || !okExitCodes.Contains(code))
        {
            var why = outcome.NotStarted ? "did not start" : outcome.TimedOut ? "timed out" : $"exited with {outcome.ExitCode}";
            throw new ScannerException($"{image} {why}: {Tail(outcome.Stderr)}");
        }

        return (output.ToString(), code);
    }

    private async Task RemoveAsync(string container) =>
        await ProcessRunner.RunAsync(
            new ProcessSpec(options.ContainerCommand, ["rm", "-f", "--ignore", container], Path.GetTempPath(), null, options.EngineCommandTimeout),
            _ => { },
            CancellationToken.None);

    /// <summary>Whether a finding on lines <paramref name="start"/> to <paramref name="end"/> touches a line the task added.</summary>
    private static bool Touches(Dictionary<string, SortedSet<int>> added, string? path, int start, int end) =>
        path is not null && added.TryGetValue(path, out var lines) && lines.GetViewBetween(start, Math.Max(start, end)).Count > 0;

    private static int LineOf(JsonElement result, string position) =>
        result.TryGetProperty(position, out var at) && at.ValueKind == JsonValueKind.Object && at.TryGetProperty("line", out var line) && line.TryGetInt32(out var number)
            ? number
            : 0;

    private List<string> CopyChanged(string worktree, IReadOnlyList<string> changed, string target)
    {
        var copied = new List<string>();
        foreach (var path in changed)
        {
            var source = Path.Combine(worktree, path);
            var info = new FileInfo(source);
            // Links are not followed (a link could bring a file of the machine into the scan), scanner configs not copied.
            if (!info.Exists || info.Length > Scanners.MaxFileBytes || info.LinkTarget is not null || ScannerConfigFiles.Contains(info.Name))
            {
                continue;
            }

            var destination = Path.Combine(target, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination);
            copied.Add(path);
        }

        Directory.CreateDirectory(target);
        return copied;
    }

    /// <summary>A file OSV-Scanner reads packages from.</summary>
    public static bool IsDependencyFile(string path)
    {
        var name = Path.GetFileName(path);
        return DependencyFiles.Contains(name) || RequirementsFile().IsMatch(name);
    }

    private static void Write(string root, string path, string content)
    {
        var destination = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, content);
    }

    private static string? Relative(string? scanned)
    {
        if (scanned is null)
        {
            return null;
        }

        var path = scanned.Replace('\\', '/');
        return path.StartsWith("/src/", StringComparison.Ordinal) ? path[5..] : path.TrimStart('/');
    }

    private static JsonDocument Parse(string json, string tool)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException e)
        {
            throw new ScannerException($"{tool} gave no JSON report: {e.Message} {Tail(json)}");
        }
    }

    private static JsonElement[] Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray()]
            : [];

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string OneLine(string? text)
    {
        var line = string.Join(' ', (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    private static string Tail(string text) => text.Length > 2000 ? "…" + text[^2000..] : text;

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"^requirements.*\.txt$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RequirementsFile();
}

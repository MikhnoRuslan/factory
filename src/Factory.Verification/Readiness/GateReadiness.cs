using System.Globalization;
using System.Text.RegularExpressions;
using Factory.Domain.Profiles;
using Factory.Domain.Readiness;
using Factory.Verification.Gates;
using Factory.Workspace;

namespace Factory.Verification.Readiness;

/// <summary>
/// What the profile, the build and the gates need (T-035), checked with the code acceptance runs with: the files the
/// profile names, the interpreters of its scripts, the scanners' images, and then the full run — restore, build,
/// services and every enabled gate on the base commit, the way acceptance runs them.
/// </summary>
public sealed partial class GateReadiness(
    VerificationOptions options, WorkspaceManager workspaces, AcceptanceEnvironment environment, AcceptanceGates gates) : IReadinessCheck
{
    private static readonly string[] ScriptFolders = [".factory", ".claude", ".agents"];

    private readonly DotnetSca _dotnet = new(options);

    public int Order => 100;

    public ReadinessGroup FirstGroup => ReadinessGroup.Profile;

    public async Task<IReadOnlyList<ReadinessItem>> CheckAsync(ReadinessContext context, CancellationToken cancellationToken = default)
    {
        var items = new List<ReadinessItem>();
        items.AddRange(ProfileFiles(context));
        items.AddRange(context.Files is { } stored ? Interpreters(stored) : Interpreters(context.Checkout));
        await context.CheckingAsync(ReadinessGroup.Security, items, cancellationToken);
        items.AddRange(await SecurityAsync(context, cancellationToken));
        await context.CheckingAsync(ReadinessGroup.Build, items, cancellationToken);
        items.AddRange(await BuildAndGatesAsync(context, items, cancellationToken));
        return items;
    }

    /// <summary>
    /// The skills and prompt files the profile names exist under <c>.factory/</c>, where the steps read them: a skill is
    /// a folder or a file, a prompt that looks like a file name (<c>prompts/x.md</c>) a file; other prompts are inline.
    /// A project on the factory source (T-036) is checked against its latest stored version, not the checkout.
    /// </summary>
    public static IEnumerable<ReadinessItem> ProfileFiles(ReadinessContext context)
    {
        var root = Path.GetFullPath(Path.Combine(context.Checkout, ".factory"));
        var named = context.Profile.Skills.Select(s => (Kind: "skill", s.Path))
            .Concat(context.Profile.CustomSteps.Where(s => s.Enabled && s.Prompt is not null && PromptFile().IsMatch(s.Prompt)).Select(s => (Kind: "prompt", Path: s.Prompt!)));
        foreach (var (kind, path) in named)
        {
            bool found;
            if (context.Files is { } stored)
            {
                var storedPath = ProjectFiles.NormalizePath(ProjectFiles.FactoryFolder + path.Trim('/'));
                found = storedPath is not null && (stored.Get(storedPath) is not null || (kind == "skill" && stored.HasFolder(storedPath)));
            }
            else
            {
                var full = Path.GetFullPath(Path.Combine(root, path.TrimStart('/')));
                var inside = full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                found = inside && (File.Exists(full) || (kind == "skill" && Directory.Exists(full)));
            }

            yield return new ReadinessItem(ReadinessGroup.Profile, $"{kind}:{path}", found ? ReadinessStatus.Ok : ReadinessStatus.Failed,
                found ? "file_found" : "file_missing", new Dictionary<string, string> { ["path"] = path });
        }
    }

    /// <summary>Every stored script (T-036) has the interpreter its shebang names.</summary>
    public static IEnumerable<ReadinessItem> Interpreters(ProjectFileTree stored)
    {
        var scripts = stored.Files
            .Where(f => !f.IsBinary)
            .Select(f => (f.Path, Interpreter: Executables.Interpreter(f.Text().Split('\n')[0].TrimEnd('\r'))))
            .Where(s => s.Interpreter is not null)
            .ToList();
        var missing = scripts.Where(s => Executables.Find(s.Interpreter!) is null)
            .Select(s => new ReadinessItem(ReadinessGroup.Profile, "script:" + s.Path, ReadinessStatus.Failed, "interpreter_missing",
                new Dictionary<string, string> { ["path"] = s.Path, ["interpreter"] = s.Interpreter! }))
            .ToList();
        return scripts.Count == 0 ? [] : missing.Count > 0 ? missing
            : [new ReadinessItem(ReadinessGroup.Profile, "scripts", ReadinessStatus.Ok, "interpreters_found",
                new Dictionary<string, string> { ["count"] = scripts.Count.ToString(CultureInfo.InvariantCulture) })];
    }

    /// <summary>Every script under the factory's and the agents' folders has the interpreter its shebang names.</summary>
    public static IEnumerable<ReadinessItem> Interpreters(string checkout)
    {

        var scripts = 0;
        var missing = new List<ReadinessItem>();
        foreach (var folder in ScriptFolders.Select(f => Path.Combine(checkout, f)).Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (FirstLine(file) is not { } line || Executables.Interpreter(line) is not { } interpreter)
                {
                    continue;
                }

                scripts++;
                if (Executables.Find(interpreter) is null)
                {
                    missing.Add(new ReadinessItem(ReadinessGroup.Profile, "script:" + Relative(checkout, file), ReadinessStatus.Failed, "interpreter_missing",
                        new Dictionary<string, string> { ["path"] = Relative(checkout, file), ["interpreter"] = interpreter }));
                }
            }
        }

        return scripts == 0 ? [] : missing.Count > 0 ? missing
            : [new ReadinessItem(ReadinessGroup.Profile, "scripts", ReadinessStatus.Ok, "interpreters_found",
                new Dictionary<string, string> { ["count"] = scripts.ToString(CultureInfo.InvariantCulture) })];
    }

    /// <summary>The container engine and the images of the enabled scanners; the forbidden paths match a file.</summary>
    private async Task<IReadOnlyList<ReadinessItem>> SecurityAsync(ReadinessContext context, CancellationToken cancellationToken)
    {
        var security = context.Profile.Acceptance.Security;
        var items = new List<ReadinessItem>();
        var files = new Lazy<List<string>>(() => Files(context.Checkout));
        var osv = security.Sca.Enabled && OsvScans(files.Value, DotnetSca.Applies(context.Checkout), security.Policies);
        var scanners = new (string Key, bool Enabled, string Image)[]
        {
            ("gate.sast", security.Sast.Enabled, options.Scanners.Semgrep),
            ("gate.secrets", security.Secrets.Enabled, options.Scanners.Gitleaks),
            ("gate.sca", security.Sca.Enabled, options.Scanners.OsvScanner),
        };

        (int? ExitCode, string Output)? engine = scanners.Any(s => s.Enabled && (s.Key != "gate.sca" || osv))
            ? await EngineAsync(["version"], context.Checkout, cancellationToken)
            : null;
        foreach (var (key, enabled, image) in scanners)
        {
            if (enabled && key == "gate.sca" && !osv)
            {
                // A .NET repository's own packages are checked with dotnet after restore (gate.sca.dotnet); a
                // repository with nothing either reads passes the gate without checking anything.
                if (!DotnetSca.Applies(context.Checkout))
                {
                    items.Add(new ReadinessItem(ReadinessGroup.Security, key, ReadinessStatus.Warning, "sca_nothing_to_scan"));
                }
            }
            else if (!enabled)
            {
                items.Add(new ReadinessItem(ReadinessGroup.Security, key, ReadinessStatus.Off, "off"));
            }
            else if (engine is not { ExitCode: 0 })
            {
                items.Add(new ReadinessItem(ReadinessGroup.Security, key, ReadinessStatus.Failed, "engine_missing",
                    new Dictionary<string, string> { ["engine"] = options.ContainerCommand }, engine?.Output));
            }
            else
            {
                // The image is pulled at the first scan; a server without access to the registry fails there.
                var exists = await EngineAsync(["image", "inspect", "--format", "{{.Id}}", image], context.Checkout, cancellationToken);
                items.Add(new ReadinessItem(ReadinessGroup.Security, key, exists.ExitCode == 0 ? ReadinessStatus.Ok : ReadinessStatus.Warning,
                    exists.ExitCode == 0 ? "image_found" : "image_missing", new Dictionary<string, string> { ["image"] = image }));
            }
        }

        if (!security.Policies.Enabled)
        {
            items.Add(new ReadinessItem(ReadinessGroup.Security, "gate.policies", ReadinessStatus.Off, "off"));
            return items;
        }

        if (security.Policies.ForbiddenPaths.Count == 0)
        {
            items.Add(new ReadinessItem(ReadinessGroup.Security, "gate.policies", ReadinessStatus.Ok, "paths_none"));
            return items;
        }

        var unmatched = security.Policies.ForbiddenPaths.Where(p => !files.Value.Any(f => SecurityScanners.Matches(f, p))).ToList();
        items.Add(unmatched.Count == 0
            ? new ReadinessItem(ReadinessGroup.Security, "gate.policies", ReadinessStatus.Ok, "paths_match",
                new Dictionary<string, string> { ["count"] = security.Policies.ForbiddenPaths.Count.ToString(CultureInfo.InvariantCulture) })
            : new ReadinessItem(ReadinessGroup.Security, "gate.policies", ReadinessStatus.Warning, "paths_match_nothing",
                new Dictionary<string, string> { ["paths"] = string.Join(", ", unmatched) }));
        return items;
    }

    /// <summary>
    /// Whether OSV-Scanner has something to read in the repository (T-042): dependency files of any ecosystem, but in a
    /// .NET repository not NuGet's lock files (dotnet checks those packages) unless the profile lists allowed licenses,
    /// which only OSV-Scanner checks.
    /// </summary>
    public static bool OsvScans(IEnumerable<string> files, bool dotnet, PoliciesSettings policies)
    {
        var licenses = policies.Enabled && policies.AllowedLicenses.Count > 0;
        return files.Any(f => SecurityScanners.IsDependencyFile(f) && (!dotnet || licenses || !DotnetSca.IsNuGetLockFile(f)));
    }

    /// <summary>
    /// The SCA of a .NET repository on the base commit after its restore (T-042): how many vulnerable packages it has
    /// (a warning: they do not block tasks, but they are there), or why <c>dotnet list package</c> cannot tell.
    /// </summary>
    public static ReadinessItem DotnetScaItem(DotnetScaReport? report, string? error)
    {
        const string Key = "gate.sca.dotnet";
        if (error is not null)
        {
            return new ReadinessItem(ReadinessGroup.Security, Key, ReadinessStatus.Failed, "sca_dotnet_failed", null, error);
        }

        if (report is null)
        {
            return new ReadinessItem(ReadinessGroup.Security, Key, ReadinessStatus.Warning, "sca_dotnet_not_run");
        }

        var parameters = new Dictionary<string, string>
        {
            ["projects"] = report.Projects.ToString(CultureInfo.InvariantCulture),
            ["seconds"] = Seconds(report.Took),
        };
        if (report.Vulnerabilities.Count > 0)
        {
            parameters["count"] = report.Vulnerabilities.Count.ToString(CultureInfo.InvariantCulture);
            parameters["high"] = report.Vulnerabilities.Count(v => v.Severity >= Severity.High).ToString(CultureInfo.InvariantCulture);
            var list = string.Join('\n', report.Vulnerabilities
                .OrderByDescending(v => v.Severity).ThenBy(v => v.Package, StringComparer.OrdinalIgnoreCase)
                .Select(v => $"{v.Severity.ToString().ToLowerInvariant()} {v.Package} {v.Version}{(v.Transitive ? " (transitive)" : "")} {v.Advisory}"));
            return new ReadinessItem(ReadinessGroup.Security, Key, ReadinessStatus.Warning, "sca_dotnet_vulnerable", parameters, list);
        }

        if (report.WithoutNugetOrg)
        {
            parameters["sources"] = string.Join(", ", report.Sources);
            return new ReadinessItem(ReadinessGroup.Security, Key, ReadinessStatus.Warning, "sca_dotnet_no_nuget_org", parameters);
        }

        return new ReadinessItem(ReadinessGroup.Security, Key, ReadinessStatus.Ok, "sca_dotnet_clean", parameters);
    }

    /// <summary>Restore, build and services as acceptance prepares them, then every test gate on the base commit.</summary>
    private async Task<IReadOnlyList<ReadinessItem>> BuildAndGatesAsync(ReadinessContext context, IReadOnlyList<ReadinessItem> before, CancellationToken cancellationToken)
    {
        var items = new List<ReadinessItem>();
        var tests = context.Profile.Acceptance.Tests;
        var workspace = await workspaces.EnsureBaseAsync(context.Project.Id, context.Project.RepoUrl, context.Commit, cancellationToken);

        if (context.Profile.Environment?.Services?.File is { } compose && !File.Exists(Path.Combine(context.Checkout, compose)))
        {
            items.Add(new ReadinessItem(ReadinessGroup.Build, "services", ReadinessStatus.Failed, "file_missing", new Dictionary<string, string> { ["path"] = compose }));
        }

        IReadOnlyList<GateResult> results = [];
        string? notRun = null;
        await using (var prepared = await environment.PrepareAsync(workspace, context.Profile.Environment, context.ServicesName, cancellationToken))
        {
            foreach (var (step, runs) in new[] { ("restore", prepared.Restore), ("build", prepared.Build) })
            {
                foreach (var run in runs)
                {
                    items.Add(new ReadinessItem(ReadinessGroup.Build, $"{step}:{run.Command}", run.Succeeded ? ReadinessStatus.Ok : ReadinessStatus.Failed,
                        run.Succeeded ? "command_passed" : run.TimedOut ? "command_timed_out" : "command_failed",
                        new Dictionary<string, string> { ["command"] = run.Command, ["seconds"] = Seconds(run.Duration) },
                        run.Succeeded ? null : run.Output));
                }
            }

            if (prepared.Services is not null)
            {
                items.Add(new ReadinessItem(ReadinessGroup.Build, "services", ReadinessStatus.Ok, "services_ready"));
            }

            if (context.Profile.Acceptance.Security.Sca.Enabled && DotnetSca.Applies(workspace.Path))
            {
                items.Add(await DotnetScaAsync(workspace.Path, prepared, cancellationToken));
            }

            // The project's own variables (T-045): which ones the commands got, never their values; only when a command ran.
            if (prepared.ProjectVariables.Count > 0 && prepared.Restore.Count + prepared.Build.Count > 0)
            {
                items.Add(new ReadinessItem(ReadinessGroup.Build, "variables", ReadinessStatus.Ok, "variables_set", new Dictionary<string, string>
                {
                    ["count"] = prepared.ProjectVariables.Count.ToString(CultureInfo.InvariantCulture),
                    ["names"] = string.Join(", ", prepared.ProjectVariables),
                }));
            }

            if (prepared.Status == PreparationStatus.Ready)
            {
                await context.CheckingAsync(ReadinessGroup.Gates, [.. before, .. items], cancellationToken);
                results = await gates.RunAsync(workspace, prepared, tests, new GateRun(GatePurpose.Readiness, context.Commit), cancellationToken);
            }
            else
            {
                notRun = prepared.Error ?? prepared.Status.ToString();
                if (!items.Any(i => i.Status == ReadinessStatus.Failed))
                {
                    items.Add(new ReadinessItem(ReadinessGroup.Build, "prepare", ReadinessStatus.Failed, "prepare_failed",
                        new Dictionary<string, string> { ["error"] = notRun }));
                }
            }
        }

        var defaults = AcceptanceGates.Defaults(context.Checkout, AcceptanceGates.SplitsIntegration(tests));
        if (AcceptanceGates.SplitsIntegration(tests) && string.IsNullOrWhiteSpace(tests.Unit.Command) && TestProjectsItem(context.Checkout) is { } split)
        {
            items.Add(split);
        }

        var gateSettings = new (GateKind Kind, GateSettings Settings)[]
        {
            (GateKind.Unit, tests.Unit), (GateKind.Integration, tests.Integration), (GateKind.Property, tests.Property),
            (GateKind.Lint, tests.Lint), (GateKind.Coverage, tests.Coverage), (GateKind.Mutation, tests.Mutation),
        };
        foreach (var (kind, settings) in gateSettings)
        {
            items.Add(Gate(kind, settings, settings.Command ?? defaults.GetValueOrDefault(kind), results.FirstOrDefault(r => r.Kind == kind), notRun, context.Checkout));
        }

        if (tests.Lint.Enabled && (tests.Lint.Command ?? defaults.GetValueOrDefault(GateKind.Lint)) is { } lint
            && lint.Contains("dotnet format", StringComparison.Ordinal) && !File.Exists(Path.Combine(context.Checkout, ".editorconfig")))
        {
            items.Add(new ReadinessItem(ReadinessGroup.Gates, "lint.editorconfig", ReadinessStatus.Warning, "no_editorconfig"));
        }

        return items;
    }

    private async Task<ReadinessItem> DotnetScaAsync(string folder, PreparedEnvironment prepared, CancellationToken cancellationToken)
    {
        if (prepared.Status == PreparationStatus.RestoreFailed)
        {
            return DotnetScaItem(null, null);
        }

        try
        {
            return DotnetScaItem(await _dotnet.RunAsync(folder, prepared.Variables, prepared.Secrets, cancellationToken), null);
        }
        catch (ScannerException e)
        {
            return DotnetScaItem(null, e.Message);
        }
    }

    /// <summary>
    /// A gate's item: off, without a command (it will be skipped), or as its run on the base commit came out. A command
    /// that failed without results is broken; failing tests are only the base commit's, which the baseline forgives.
    /// </summary>
    public static ReadinessItem Gate(GateKind kind, GateSettings settings, string? command, GateResult? result, string? notRun, string checkout)
    {
        var key = "gate." + AcceptanceGates.Name(kind);
        if (!settings.Enabled)
        {
            return new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Off, "off");
        }

        if (command is null && kind is not GateKind.Coverage)
        {
            return new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Warning, "no_command", Fix: kind == GateKind.Unit ? UnitFix(checkout) : null);
        }

        var parameters = new Dictionary<string, string>();
        if (command is not null)
        {
            parameters["command"] = command;
        }

        if (result is null)
        {
            return new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Warning, notRun is null ? "not_run" : "not_run_build_failed", parameters);
        }

        parameters["summary"] = result.Summary;
        parameters["seconds"] = Seconds(result.Duration);
        return result.Status switch
        {
            GateStatus.Passed => new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Ok, "gate_passed", parameters),
            GateStatus.Skipped when kind == GateKind.Mutation => new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Ok, "mutation_not_run", parameters),
            GateStatus.Failed when kind == GateKind.Lint && result.Failed.All(f => f == AcceptanceGates.ExitCodeFailure) && FormatFindings(command!, result)
                => LintOnBase(key, parameters, command!, result),
            GateStatus.Skipped => new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Ok, "gate_nothing_to_run", parameters),
            GateStatus.NotConfigured => new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Warning, "no_command", parameters,
                Fix: kind == GateKind.Unit ? UnitFix(checkout) : null),
            _ when result.Failed.Count > 0 && result.Failed.All(f => f is AcceptanceGates.ExitCodeFailure or AcceptanceGates.TimedOut or AcceptanceGates.NotStarted)
                => new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Failed, "gate_broken", parameters, result.Output),
            _ when result.Failed.Count == 0 && result.Score is not null
                => new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Warning, "gate_below_threshold", parameters, result.Output),
            _ => new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Warning, "gate_fails_on_base",
                new Dictionary<string, string>(parameters) { ["count"] = result.Failed.Count.ToString(CultureInfo.InvariantCulture) }, result.Output),
        };
    }

    /// <summary>
    /// The linter fails on the base commit: an unformatted repository, not a broken gate. A gate on the changed files
    /// (<c>{changed}</c>) does not blame tasks for it; one on the whole repository would forgive every task, so it gets
    /// a fix that checks only the changed files where the factory knows how (<c>dotnet format --include</c>).
    /// </summary>
    private static ReadinessItem LintOnBase(string key, Dictionary<string, string> parameters, string command, GateResult result)
    {
        if (command.Contains(AcceptanceGates.ChangedPlaceholder, StringComparison.Ordinal))
        {
            return new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Warning, "lint_fails_on_base", parameters, result.Output);
        }

        var fix = command.Contains("dotnet format", StringComparison.Ordinal)
            ? new ReadinessFix("acceptance.tests.lint.command", command.TrimEnd() + " --include " + AcceptanceGates.ChangedPlaceholder)
            : null;
        return new ReadinessItem(ReadinessGroup.Gates, key, ReadinessStatus.Warning, "lint_fails_on_base_whole", parameters, result.Output, fix);
    }

    /// <summary>
    /// The linter failed because it found something, not because it could not run: <c>dotnet format --verify-no-changes</c>
    /// says so with exit code 2 (other codes are its own errors); for other linters a non-zero exit is all there is.
    /// </summary>
    private static bool FormatFindings(string command, GateResult result) =>
        !command.Contains("dotnet format", StringComparison.Ordinal) || result.ExitCode == 2;

    /// <summary>Which test projects the unit gate leaves to the integration gate, when the repository has any.</summary>
    public static ReadinessItem? TestProjectsItem(string checkout)
    {
        var projects = TestProjects.Find(checkout);
        if (!projects.Any(p => p.Integration))
        {
            return null;
        }

        string Names(bool integration) => string.Join(", ", projects.Where(p => p.Integration == integration).Select(p => Path.GetFileNameWithoutExtension(p.Path)));
        return new ReadinessItem(ReadinessGroup.Gates, "tests.projects", ReadinessStatus.Ok, "test_projects_split",
            new Dictionary<string, string> { ["unit"] = Names(false) is { Length: > 0 } unit ? unit : "—", ["integration"] = Names(true) });
    }

    /// <summary>
    /// The unit command for a repository whose tests run on Microsoft.Testing.Platform, where the stack gives none: its
    /// <c>dotnet test</c> with the results the gate reads (xUnit v3 writes its own TRX).
    /// </summary>
    public static ReadinessFix? UnitFix(string checkout)
    {
        string? target;
        try
        {
            target = BuildCommands.UsesTestingPlatform(checkout) ? BuildCommands.DotnetTarget(checkout) : null;
        }
        catch (EnvironmentException)
        {
            target = null;
        }

        if (target is null)
        {
            return null;
        }

        var report = UsesXunitV3(checkout) ? "--report-xunit-trx" : "--report-trx";
        var raw = target.Trim('"');
        var option = raw.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) || raw.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ? "--solution" : "--project";
        return new ReadinessFix("acceptance.tests.unit.command", $"dotnet test {option} {target} --no-build {{filter}} {report} --results-directory {{results}}");
    }

    private static readonly string[] BuildProps = ["Directory.Packages.props", "Directory.Build.props"];

    private static bool UsesXunitV3(string checkout) =>
        BuildProps.Select(f => Path.Combine(checkout, f))
            .Concat(Directory.EnumerateFiles(checkout, "*.csproj", SearchOption.AllDirectories).Take(200))
            .Where(File.Exists)
            .Any(f => File.ReadAllText(f).Contains("xunit.v3", StringComparison.OrdinalIgnoreCase));

    private async Task<(int? ExitCode, string Output)> EngineAsync(IReadOnlyList<string> arguments, string folder, CancellationToken cancellationToken)
    {
        var output = new List<string>();
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec(options.ContainerCommand, arguments, folder, null, options.EngineCommandTimeout), line => output.Add(line), cancellationToken);
        return (outcome.NotStarted ? null : outcome.ExitCode, string.Join('\n', output.TakeLast(40)) + (outcome.Stderr.Length > 0 ? "\n" + outcome.Stderr : ""));
    }

    private static List<string> Files(string checkout) =>
        [.. Directory.EnumerateFiles(checkout, "*", SearchOption.AllDirectories)
            .Select(f => Relative(checkout, f))
            .Where(f => !f.StartsWith(".git/", StringComparison.Ordinal))];

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string? FirstLine(string file)
    {
        try
        {
            using var reader = new StreamReader(file);
            var buffer = new char[256];
            var read = reader.Read(buffer, 0, buffer.Length);
            var text = new string(buffer, 0, read);
            return text.Split('\n')[0].TrimEnd('\r');
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Seconds(TimeSpan duration) => Math.Round(duration.TotalSeconds).ToString(CultureInfo.InvariantCulture);

    /// <summary>A custom step prompt that names a file under <c>.factory/</c>, as the step runner reads it.</summary>
    [GeneratedRegex(@"^[\w./-]+\.(md|txt)$")]
    private static partial Regex PromptFile();
}

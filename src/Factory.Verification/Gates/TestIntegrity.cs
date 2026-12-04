using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Domain.Profiles;
using Factory.Workspace;

namespace Factory.Verification.Gates;

/// <summary>An existing test the change removes, renames or skips on purpose, as Implement declared it (<c>removed_tests</c>).</summary>
public sealed record RemovedTest(string Name, string Reason)
{
    /// <summary>
    /// Whether the declaration covers a test: its full name, its name without the namespace and class (the runner's
    /// <c>Class.Method</c> or <c>Method</c>), or a class or namespace it lives in.
    /// </summary>
    public bool Covers(string test)
    {
        var name = Name.Trim();
        // A parameterized test's arguments (Rounds(value: 2)) are not part of the name a declaration gives.
        var method = test.Split('(')[0];
        return name.Length > 0
            && (test.Equals(name, StringComparison.Ordinal)
                || method.Equals(name, StringComparison.Ordinal)
                || test.EndsWith("." + name, StringComparison.Ordinal)
                || method.EndsWith("." + name, StringComparison.Ordinal)
                || method.StartsWith(name + ".", StringComparison.Ordinal));
    }

    /// <summary>The declarations in the results of a task's implementation runs (JSON), the last one of a name winning.</summary>
    public static IReadOnlyList<RemovedTest> FromResults(IEnumerable<string> implementResults)
    {
        var declared = new Dictionary<string, RemovedTest>(StringComparer.Ordinal);
        foreach (var json in implementResults)
        {
            JsonNode? result;
            try
            {
                result = JsonNode.Parse(json);
            }
            catch (System.Text.Json.JsonException)
            {
                continue;
            }

            foreach (var test in (result?["removed_tests"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (Text(test["name"]) is { Length: > 0 } name)
                {
                    declared[name.Trim()] = new RemovedTest(name.Trim(), Text(test["reason"])?.Trim() ?? "");
                }
            }
        }

        return [.. declared.Values];
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// <summary>
/// The <c>integrity</c> gate (T-043, ADR-0011): checks in code what the <c>acceptance-fix</c> skill asks of the agent,
/// that the change left the tests and the checks alone. Compared with the baseline, it fails when a test that ran on
/// the base commit (passed or failed) is missing or skipped now and Implement did not declare it in
/// <c>removed_tests</c>; and when the change touches CI files, <c>.factory/</c>, test runner, coverage or mutation
/// configuration, the <c>test</c>/<c>lint</c> scripts of a <c>package.json</c>, or adds a coverage or mutation
/// exclusion. Declared removals pass and are listed with their reasons for the critic and the human.
/// </summary>
public static partial class TestIntegrity
{
    /// <summary>CI configuration: the change must not alter how the project is checked outside the factory either.</summary>
    public static readonly string[] CiFiles =
    [
        "/.github/workflows/", "/.github/actions/", "/.gitlab-ci.yml", "/.gitlab/ci/", "azure-pipelines*.yml", "azure-pipelines*.yaml",
        "/.azure-pipelines/", "/.pipelines/", "Jenkinsfile", "/.circleci/", "/bitbucket-pipelines.yml", "/.buildkite/", "/.drone.yml",
        "/.travis.yml", "/appveyor.yml", "/.appveyor.yml", "/.woodpecker.yml", "/.woodpecker/",
    ];

    /// <summary>Test runner configuration: what runs, how it is filtered, what counts as a pass.</summary>
    public static readonly string[] TestRunnerFiles =
    [
        "*.runsettings", "xunit.runner.json", "testconfig.json", "*.testconfig.json", "jest.config.*", "vitest.config.*", "vitest.workspace.*",
        "karma.conf.*", "playwright.config.*", ".mocharc*", "pytest.ini", "tox.ini", "phpunit.xml", "phpunit.xml.dist",
    ];

    /// <summary>Coverage and mutation configuration: thresholds and exclusions.</summary>
    public static readonly string[] CoverageFiles =
    [
        "stryker-config.json", "stryker-config.yaml", "stryker-config.yml", "stryker.conf.*", ".coveragerc", "codecov.yml", ".codecov.yml",
        ".nycrc", ".nycrc.*", "coverlet.json", ".c8rc", ".c8rc.*",
    ];

    /// <summary>The rule of a finding about a test removed as declared: listed with its reason, not blocking.</summary>
    public const string RemovedRule = "removed_test";

    /// <summary>The profile's folder: gate commands, thresholds, forbidden paths.</summary>
    public const string FactoryFolder = "/.factory/";

    private static readonly GateKind[] TestKinds = [GateKind.Unit, GateKind.Integration, GateKind.Property];

    public static async Task<GateResult> RunAsync(
        WorkspaceManager workspaces, TaskWorkspace workspace, string baseCommit, Baseline? baseline, IReadOnlyList<GateResult> gates,
        IReadOnlyList<RemovedTest> declared, CancellationToken cancellationToken = default)
    {
        var started = DateTime.UtcNow;
        var touched = await workspaces.TouchedPathsAsync(workspace, baseCommit, cancellationToken);
        var diff = await workspaces.DiffAsync(workspace, baseCommit, null, 0, cancellationToken);
        var head = await workspaces.HeadAsync(workspace, cancellationToken);
        var packages = new List<PackageScripts>();
        foreach (var path in touched.Where(p => p.Split('/')[^1] == "package.json").Distinct(StringComparer.Ordinal))
        {
            packages.Add(new PackageScripts(path,
                await workspaces.ReadAtAsync(workspace, baseCommit, path, cancellationToken), await workspaces.ReadAtAsync(workspace, head, path, cancellationToken)));
        }

        return Check(baseline, gates, touched, diff, declared, packages) with { Duration = DateTime.UtcNow - started };
    }

    /// <param name="touched">Every path the change touched, deleted ones included.</param>
    /// <param name="diff">The change as a patch without context lines.</param>
    /// <param name="packages">The <c>package.json</c> files the change touched, before and after it.</param>
    public static GateResult Check(
        Baseline? baseline, IReadOnlyList<GateResult> gates, IReadOnlyList<string> touched, string diff, IReadOnlyList<RemovedTest> declared,
        IReadOnlyList<PackageScripts>? packages = null)
    {
        var (findings, compared) = Tests(baseline, gates, declared);
        findings.AddRange(Paths(touched));
        findings.AddRange(AddedLines(diff));
        findings.AddRange((packages ?? []).SelectMany(Scripts));

        var blocking = findings.Where(f => f.Blocking).ToList();
        var removed = findings.Count(f => f.Rule == RemovedRule);
        string summary;
        if (blocking.Count > 0)
        {
            var kinds = blocking.GroupBy(f => f.Rule).Select(g => string.Create(CultureInfo.InvariantCulture, $"{g.Count()} {Describe(g.Key)}"));
            summary = $"{string.Join(", ", kinds)}.";
        }
        else
        {
            summary = compared ? "Tests and checks unchanged." : "Checks unchanged; no test list of the base commit to compare tests with.";
        }

        if (removed > 0)
        {
            summary += string.Create(CultureInfo.InvariantCulture, $" {removed} tests removed as declared.");
        }

        var failures = blocking.Select(f => f.Message).ToList();
        return new GateResult(GateKind.Integrity, blocking.Count > 0 ? GateStatus.Failed : GateStatus.Passed, null, TimeSpan.Zero, summary,
            failures, failures, [], [], Findings: findings);
    }

    private static string Describe(string rule) => rule switch
    {
        "missing_test" => "tests missing",
        "skipped_test" => "tests skipped",
        "ci_file" => "CI files changed",
        "factory_file" => ".factory/ files changed",
        "test_config" => "test runner configuration files changed",
        "coverage_config" => "coverage or mutation configuration files changed",
        "gate_command" => "test or lint scripts changed",
        "coverage_exclusion" => "coverage or mutation exclusions added",
        _ => rule,
    };

    /// <summary>Tests of the base commit that did not run now; whether there was a list to compare with.</summary>
    private static (List<SecurityFinding> Findings, bool Compared) Tests(Baseline? baseline, IReadOnlyList<GateResult> gates, IReadOnlyList<RemovedTest> declared)
    {
        var findings = new List<SecurityFinding>();
        var now = gates.Where(g => TestKinds.Contains(g.Kind) && g.Tests is not null).ToList();
        // A test may move from one gate to another (a new integration test project): it is there if any gate ran it.
        var ran = now.SelectMany(g => g.Tests!).ToHashSet(StringComparer.Ordinal);
        var skipped = now.SelectMany(g => g.Skipped ?? []).ToHashSet(StringComparer.Ordinal);
        var compared = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gate in now)
        {
            if (baseline?.Tests is null || !baseline.Tests.TryGetValue(gate.Kind, out var before))
            {
                continue;
            }

            compared = true;
            foreach (var test in before.Where(t => !ran.Contains(t) && seen.Add(t)))
            {
                if (declared.FirstOrDefault(d => d.Covers(test)) is { } declaration)
                {
                    findings.Add(new SecurityFinding(RemovedRule, Severity.Low,
                        $"`{test}` removed as declared: {(declaration.Reason.Length > 0 ? declaration.Reason : "no reason given")}"));
                }
                else if (skipped.Contains(test))
                {
                    findings.Add(new SecurityFinding("skipped_test", Severity.High,
                        $"`{test}` ran on the base commit and is skipped now; skipping a test needs a declaration in removed_tests.", Blocking: true));
                }
                else
                {
                    findings.Add(new SecurityFinding("missing_test", Severity.High,
                        $"`{test}` ran on the base commit and is missing now; removing or renaming a test needs a declaration in removed_tests.", Blocking: true));
                }
            }
        }

        return (findings, compared);
    }

    /// <summary>Files the change must not touch: CI, <c>.factory/</c>, test runner, coverage and mutation configuration.</summary>
    private static IEnumerable<SecurityFinding> Paths(IReadOnlyList<string> touched)
    {
        foreach (var path in touched.Distinct(StringComparer.Ordinal))
        {
            var (rule, what) = SecurityScanners.Matches(path, FactoryFolder) ? ("factory_file", "the factory's profile folder")
                : CiFiles.Any(p => SecurityScanners.Matches(path, p)) ? ("ci_file", "a CI file")
                : TestRunnerFiles.Any(p => SecurityScanners.Matches(path, p)) ? ("test_config", "test runner configuration")
                : CoverageFiles.Any(p => SecurityScanners.Matches(path, p)) ? ("coverage_config", "coverage or mutation configuration")
                : (null, null);
            if (rule is not null)
            {
                yield return new SecurityFinding(rule, Severity.High, $"The change touches {what}: `{path}`.", path, Blocking: true);
            }
        }
    }

    /// <summary>
    /// The <c>test</c> and <c>lint</c> scripts (and <c>test:*</c>, <c>lint:*</c>) of a <c>package.json</c> that existed
    /// before the change: the default gate commands run them, so a changed, added or removed one is a changed gate.
    /// </summary>
    private static IEnumerable<SecurityFinding> Scripts(PackageScripts package)
    {
        if (package.Before is null)
        {
            yield break;
        }

        var before = ScriptsOf(package.Before);
        var after = package.After is null ? [] : ScriptsOf(package.After);
        foreach (var name in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            if (before.GetValueOrDefault(name) != after.GetValueOrDefault(name))
            {
                yield return new SecurityFinding("gate_command", Severity.High,
                    $"`{package.Path}` changes its `{name}` script, which the test gates run.", package.Path, Blocking: true);
            }
        }
    }

    private static Dictionary<string, string?> ScriptsOf(string json)
    {
        try
        {
            return (JsonNode.Parse(json)?["scripts"] as JsonObject ?? [])
                .Where(s => s.Key is "test" or "lint" || s.Key.StartsWith("test:", StringComparison.Ordinal) || s.Key.StartsWith("lint:", StringComparison.Ordinal))
                .ToDictionary(s => s.Key, s => s.Value?.ToJsonString(), StringComparer.Ordinal);
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>Added coverage or mutation exclusions in code (documentation may name them).</summary>
    private static IEnumerable<SecurityFinding> AddedLines(string diff)
    {
        string? file = null;
        var header = false;
        var line = 0;
        foreach (var raw in diff.Split('\n'))
        {
            var text = raw.TrimEnd('\r');
            if (text.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                (file, header) = (null, true);
                continue;
            }

            // A removed line can itself start with "--": the file names are read only in a file's header.
            if (header && text.StartsWith("--- ", StringComparison.Ordinal))
            {
                continue;
            }

            if (header && text.StartsWith("+++ ", StringComparison.Ordinal))
            {
                file = text == "+++ /dev/null" ? null : text[4..].StartsWith("b/", StringComparison.Ordinal) ? text[6..] : text[4..];
                continue;
            }

            if (text.StartsWith("@@", StringComparison.Ordinal))
            {
                header = false;
                var hunk = Hunk().Match(text);
                line = hunk.Success ? int.Parse(hunk.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                continue;
            }

            if (header || file is null || text.Length == 0 || DocumentFiles.Contains(Path.GetExtension(file)))
            {
                continue;
            }

            var added = text[0] == '+';
            if (added && Exclusion().Match(text[1..]) is { Success: true } exclusion)
            {
                yield return new SecurityFinding("coverage_exclusion", Severity.High,
                    $"`{file}:{line.ToString(CultureInfo.InvariantCulture)}` adds a coverage or mutation exclusion ({exclusion.Value.Trim()}).", file, line, Blocking: true);
            }

            if (added)
            {
                line++;
            }
        }
    }

    [GeneratedRegex(@"^@@ -\d+(?:,\d+)? \+(\d+)")]
    private static partial Regex Hunk();

    [GeneratedRegex(@"ExcludeFromCodeCoverage|istanbul\s+ignore|[cv]8\s+ignore|pragma:\s*no\s*cover|Stryker\s+disable", RegexOptions.IgnoreCase)]
    private static partial Regex Exclusion();

    private static readonly HashSet<string> DocumentFiles = new(StringComparer.OrdinalIgnoreCase) { ".md", ".markdown", ".txt", ".rst", ".adoc" };
}

/// <summary>A <c>package.json</c> the change touched: its text on the base commit and after the change; null where it does not exist.</summary>
public sealed record PackageScripts(string Path, string? Before, string? After);

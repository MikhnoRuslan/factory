using Factory.Domain.Profiles;
using Factory.Domain.Readiness;
using Factory.Verification.Gates;
using Factory.Verification.Readiness;
using Factory.Workspace;

namespace Factory.Verification.Tests.Gates;

/// <summary>
/// SCA of a .NET repository with <c>dotnet list package --vulnerable</c> (T-042): reading its JSON (as .NET SDK 10
/// prints it), comparing with the base commit, choosing the scanner by the repository's files, the readiness item.
/// The real command needs nuget.org, so that test runs only with <c>FACTORY_GATE_TESTS=1</c>.
/// </summary>
public sealed class DotnetScaTests : IDisposable
{
    private const string Newtonsoft = "https://github.com/advisories/GHSA-5crp-9r3c-p9vr";
    private const string AspNetHttp = "https://github.com/advisories/GHSA-hxrm-9w7p-39cc";

    /// <summary>A solution: App reaches both packages through Probe, Probe references them, Clean has none.</summary>
    private const string Solution = """
        {
          "version": 1,
          "parameters": "--vulnerable --include-transitive",
          "sources": [
            "https://api.nuget.org/v3/index.json"
          ],
          "projects": [
            {
              "path": "C:/src/App/App.csproj",
              "frameworks": [
                {
                  "framework": "net10.0",
                  "transitivePackages": [
                    {
                      "id": "Microsoft.AspNetCore.Http",
                      "resolvedVersion": "2.1.0",
                      "vulnerabilities": [ { "severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-hxrm-9w7p-39cc" } ]
                    },
                    {
                      "id": "Newtonsoft.Json",
                      "resolvedVersion": "12.0.1",
                      "vulnerabilities": [ { "severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-5crp-9r3c-p9vr" } ]
                    }
                  ]
                }
              ]
            },
            { "path": "C:/src/Clean/Clean.csproj" },
            {
              "path": "C:/src/Probe/Probe.csproj",
              "frameworks": [
                {
                  "framework": "net10.0",
                  "topLevelPackages": [
                    {
                      "id": "Microsoft.AspNetCore.Http",
                      "requestedVersion": "2.1.0",
                      "resolvedVersion": "2.1.0",
                      "vulnerabilities": [ { "severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-hxrm-9w7p-39cc" } ]
                    },
                    {
                      "id": "Newtonsoft.Json",
                      "requestedVersion": "12.0.1",
                      "resolvedVersion": "12.0.1",
                      "vulnerabilities": [ { "severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-5crp-9r3c-p9vr" } ]
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "factory-dotnet-sca-" + Guid.NewGuid().ToString("N")[..8]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void The_report_lists_each_vulnerable_package_once_and_transitive_only_where_no_project_references_it()
    {
        var report = DotnetSca.Parse(Solution);

        Assert.Equal(3, report.Projects);
        Assert.False(report.WithoutNugetOrg);
        Assert.Equal(
            [("Microsoft.AspNetCore.Http", "2.1.0", Severity.High, AspNetHttp, false), ("Newtonsoft.Json", "12.0.1", Severity.High, Newtonsoft, false)],
            report.Vulnerabilities.Select(v => (v.Package, v.Version, v.Severity, v.Advisory, v.Transitive)).OrderBy(v => v.Package, StringComparer.Ordinal));
    }

    [Fact]
    public void A_package_reached_only_through_others_is_transitive_and_severities_map_to_the_profiles()
    {
        var report = DotnetSca.Parse("""
              Determining projects to restore...
            {
              "version": 1,
              "sources": [ "https://pkgs.example.com/nuget/v3/index.json" ],
              "projects": [
                {
                  "path": "/src/App/App.csproj",
                  "frameworks": [
                    {
                      "framework": "net10.0",
                      "transitivePackages": [
                        {
                          "id": "Acme.Json",
                          "resolvedVersion": "1.0.0",
                          "vulnerabilities": [
                            { "severity": "Moderate", "advisoryurl": "https://github.com/advisories/GHSA-aaaa-bbbb-cccc" },
                            { "severity": "Critical", "advisoryurl": "https://github.com/advisories/GHSA-dddd-eeee-ffff" },
                            { "severity": "Low", "advisoryurl": "https://github.com/advisories/GHSA-gggg-hhhh-iiii" }
                          ]
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """);

        Assert.True(report.WithoutNugetOrg);
        Assert.All(report.Vulnerabilities, v => Assert.True(v.Transitive));
        Assert.Equal([Severity.Medium, Severity.Critical, Severity.Low], report.Vulnerabilities.Select(v => v.Severity));
        Assert.Equal("GHSA-dddd-eeee-ffff", DotnetSca.AdvisoryId(report.Vulnerabilities[1].Advisory));
    }

    [Theory]
    [InlineData("""{ "version": 1, "problems": [ { "text": "Restore failed. Run `dotnet restore` for more details on the issue.", "level": "error" } ] }""", "Restore failed")]
    [InlineData("""{ "version": 1, "problems": [ { "project": "/src/A.csproj", "level": "error", "text": "No assets file was found for `/src/A.csproj`." } ], "projects": [ { "path": "/src/A.csproj" } ] }""", "No assets file")]
    [InlineData("error: Unable to load the service index for source https://127.0.0.1:9/v3/index.json.", "no JSON report")]
    [InlineData("""{ "version": 1 }""", "without projects")]
    public void A_report_that_cannot_tell_is_a_scanner_failure_not_a_green_gate(string output, string message)
    {
        var error = Assert.Throws<ScannerException>(() => DotnetSca.Parse(output));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Problems_that_are_only_warnings_do_not_stop_the_gate()
    {
        var report = DotnetSca.Parse("""{ "version": 1, "problems": [ { "level": "warning", "text": "A source has no vulnerability data." } ], "sources": [], "projects": [ { "path": "/src/A.csproj" } ] }""");

        Assert.Equal((1, 0), (report.Projects, report.Vulnerabilities.Count));
    }

    [Fact]
    public void Only_a_new_high_or_critical_vulnerability_the_task_brought_with_its_nuget_files_blocks()
    {
        var head = Report(
            new DotnetVulnerability("Newtonsoft.Json", "12.0.1", Severity.High, Newtonsoft, false),
            new DotnetVulnerability("Microsoft.AspNetCore.Http", "2.1.0", Severity.High, AspNetHttp, true),
            new DotnetVulnerability("Acme.Text", "1.0.0", Severity.Medium, "https://github.com/advisories/GHSA-aaaa-bbbb-cccc", false));
        // The base had the same advisory on Newtonsoft.Json, at another version even: not the task's.
        string[] known = [new DotnetVulnerability("newtonsoft.json", "11.0.2", Severity.High, Newtonsoft, false).Key];

        var findings = DotnetSca.Findings(head, known, nugetChanged: true);

        Assert.Equal(
            [("GHSA-5crp-9r3c-p9vr", false, true), ("GHSA-aaaa-bbbb-cccc", false, false), ("GHSA-hxrm-9w7p-39cc", true, false)],
            findings.Select(f => (f.Rule, f.Blocking, f.Known)).OrderBy(f => f.Rule, StringComparer.Ordinal));
        Assert.Equal("high GHSA-hxrm-9w7p-39cc at NuGet/Microsoft.AspNetCore.Http@2.1.0", findings.Single(f => f.Blocking).Label);
        Assert.Contains("Transitive", findings.Single(f => f.Blocking).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_vulnerability_published_since_the_baseline_does_not_block_a_task_that_left_the_packages_alone()
    {
        var head = Report(new DotnetVulnerability("Newtonsoft.Json", "12.0.1", Severity.Critical, Newtonsoft, false));

        var gate = DotnetSca.Gate(head, [], nugetChanged: false, osv: null);

        Assert.Equal(GateStatus.Passed, gate.Status);
        var finding = Assert.Single(gate.Findings!);
        Assert.Equal((false, false), (finding.Blocking, finding.Known));
        Assert.Contains("published since the baseline", gate.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void The_gate_fails_on_a_new_vulnerability_and_folds_in_what_osv_scanner_found_in_other_ecosystems()
    {
        var head = Report(new DotnetVulnerability("Newtonsoft.Json", "12.0.1", Severity.High, Newtonsoft, false)) with { Sources = ["https://pkgs.example.com/v3/index.json"] };
        var npm = new SecurityFinding("GHSA-xxxx-yyyy-zzzz", Severity.Medium, "Prototype pollution", Package: "npm/lodash@4.17.0", Known: true);
        var osv = new GateResult(GateKind.Sca, GateStatus.Passed, null, TimeSpan.FromSeconds(3), "1 dependency files; 0 new vulnerabilities.", [npm.Label], [], [npm.Label], [],
            Findings: [npm]);

        var gate = DotnetSca.Gate(head, known: [], nugetChanged: true, osv);

        Assert.Equal((GateKind.Sca, GateStatus.Failed), (gate.Kind, gate.Status));
        Assert.Equal(["high GHSA-5crp-9r3c-p9vr at NuGet/Newtonsoft.Json@12.0.1"], gate.NewFailures);
        Assert.Equal([npm.Label], gate.KnownFailures);
        Assert.Contains("No source is nuget.org", gate.Summary, StringComparison.Ordinal);
        Assert.Contains("Other ecosystems (OSV-Scanner): 1 dependency files", gate.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_list_of_the_base_commit_nothing_blocks()
    {
        var head = Report(new DotnetVulnerability("Newtonsoft.Json", "12.0.1", Severity.High, Newtonsoft, false));

        var gate = DotnetSca.Gate(head, known: null, nugetChanged: true, osv: null);

        Assert.Equal(GateStatus.Passed, gate.Status);
        Assert.False(Assert.Single(gate.Findings!).Blocking);
        Assert.Contains("The base commit gave no list", gate.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://api.nuget.org/v3/index.json", false)]
    [InlineData("https://data.nuget.org/v3/index.json", false)]
    [InlineData("https://pkgs.example.com/api.nuget.org/v3/index.json", true)]
    [InlineData("C:/feeds/local", true)]
    public void Only_a_nuget_org_host_counts_as_its_vulnerability_source(string source, bool without) =>
        Assert.Equal(without, (Report() with { Sources = [source] }).WithoutNugetOrg);

    [Theory]
    [InlineData("src/App/App.csproj", true)]
    [InlineData("src/Lib/Lib.fsproj", true)]
    [InlineData("Directory.Packages.props", true)]
    [InlineData("src/Directory.Build.props", true)]
    [InlineData("NuGet.Config", true)]
    [InlineData("src/App/packages.lock.json", true)]
    [InlineData("src/App/Program.cs", false)]
    [InlineData("web/package-lock.json", false)]
    public void Files_that_decide_the_nuget_packages(string path, bool nuget) => Assert.Equal(nuget, DotnetSca.IsNuGetFile(path));

    [Fact]
    public void The_command_runs_on_the_root_solutions_else_the_root_projects_else_every_project_outside_build_output()
    {
        Assert.False(DotnetSca.Applies(_root));

        Touch("src/App/App.csproj", "src/App/bin/Debug/Copy.csproj", "tests/App.Tests/App.Tests.csproj", "web/package.json");
        Assert.Equal(["src/App/App.csproj", "tests/App.Tests/App.Tests.csproj"], DotnetSca.Targets(_root));

        Touch("Tool.csproj");
        Assert.Equal(["Tool.csproj"], DotnetSca.Targets(_root));

        Touch("Orders.slnx", "Legacy.sln");
        Assert.Equal(["Legacy.sln", "Orders.slnx"], DotnetSca.Targets(_root));
        Assert.True(DotnetSca.Applies(_root));
    }

    [Theory]
    [InlineData(true, false, new[] { "src/App/packages.lock.json", "src/App/App.csproj" }, false)]
    [InlineData(true, true, new[] { "src/App/packages.lock.json" }, true)]
    [InlineData(true, false, new[] { "src/Legacy/packages.config" }, true)]
    [InlineData(true, false, new[] { "src/App/App.csproj", "web/package-lock.json" }, true)]
    [InlineData(false, false, new[] { "src/App/packages.lock.json" }, true)]
    [InlineData(false, false, new[] { "README.md" }, false)]
    public void Osv_scanner_runs_for_other_ecosystems_and_licenses(bool dotnet, bool licenses, string[] files, bool scans)
    {
        var policies = new PoliciesSettings { AllowedLicenses = licenses ? ["MIT"] : [] };

        Assert.Equal(scans, GateReadiness.OsvScans(files, dotnet, policies));
    }

    [Fact]
    public void The_readiness_item_counts_the_base_commits_vulnerabilities_as_a_warning()
    {
        var clean = GateReadiness.DotnetScaItem(Report() with { Projects = 4 }, null);
        var vulnerable = GateReadiness.DotnetScaItem(Report(
            new DotnetVulnerability("Newtonsoft.Json", "12.0.1", Severity.High, Newtonsoft, true),
            new DotnetVulnerability("Acme.Text", "1.0.0", Severity.Low, "https://github.com/advisories/GHSA-aaaa-bbbb-cccc", false)), null);
        var privateFeed = GateReadiness.DotnetScaItem(Report() with { Sources = ["https://pkgs.example.com/v3/index.json"] }, null);
        var failed = GateReadiness.DotnetScaItem(null, "dotnet list package exited with 1: no network");
        var notRun = GateReadiness.DotnetScaItem(null, null);

        Assert.Equal((ReadinessGroup.Security, "gate.sca.dotnet", ReadinessStatus.Ok, "sca_dotnet_clean", "4"),
            (clean.Group, clean.Key, clean.Status, clean.Code, clean.Params!["projects"]));
        Assert.Equal((ReadinessStatus.Warning, "sca_dotnet_vulnerable", "2", "1"),
            (vulnerable.Status, vulnerable.Code, vulnerable.Params!["count"], vulnerable.Params["high"]));
        Assert.StartsWith("high Newtonsoft.Json 12.0.1 (transitive)", vulnerable.Output, StringComparison.Ordinal);
        Assert.Equal((ReadinessStatus.Warning, "sca_dotnet_no_nuget_org"), (privateFeed.Status, privateFeed.Code));
        Assert.Equal((ReadinessStatus.Failed, "sca_dotnet_failed", "dotnet list package exited with 1: no network"), (failed.Status, failed.Code, failed.Output));
        Assert.Equal((ReadinessStatus.Warning, "sca_dotnet_not_run"), (notRun.Status, notRun.Code));
    }

    [Fact]
    public async Task The_real_command_finds_a_vulnerable_package_after_restore()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_GATE_TESTS") == "1", "Set FACTORY_GATE_TESTS=1 to ask nuget.org about vulnerable packages.");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
              <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="12.0.1" /></ItemGroup>
            </Project>
            """, Ct);
        var restore = await ProcessRunner.RunAsync(new ProcessSpec("dotnet", ["restore"], _root, null, TimeSpan.FromMinutes(5)), _ => { }, Ct);
        Assert.Equal(0, restore.ExitCode);

        var report = await new DotnetSca(new VerificationOptions { Instance = "t" }).RunAsync(_root, new Dictionary<string, string?>(), null, Ct);

        var found = Assert.Single(report.Vulnerabilities, v => v.Advisory == Newtonsoft);
        Assert.Equal(("Newtonsoft.Json", "12.0.1", Severity.High, false), (found.Package, found.Version, found.Severity, found.Transitive));
    }

    private static DotnetScaReport Report(params DotnetVulnerability[] vulnerabilities) =>
        new(vulnerabilities, ["https://api.nuget.org/v3/index.json"], 1, TimeSpan.FromSeconds(2));

    private void Touch(params string[] paths)
    {
        foreach (var path in paths)
        {
            var full = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "");
        }
    }
}

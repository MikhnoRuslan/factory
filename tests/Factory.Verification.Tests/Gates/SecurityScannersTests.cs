using Factory.Domain.Profiles;
using Factory.Verification.Gates;
using Factory.Workspace;

namespace Factory.Verification.Tests.Gates;

/// <summary>
/// The security gates of acceptance (T-017): forbidden paths without containers, and the real scanners (Semgrep,
/// gitleaks, OSV-Scanner) in Podman on a repository where the task adds a secret, a shell call and a vulnerable package
/// next to ones the base commit already had. The scanners pull images and Semgrep its rules, so that test runs only
/// with <c>FACTORY_GATE_TESTS=1</c>.
/// </summary>
public sealed class SecurityScannersTests : IAsyncLifetime
{
    private GateRepo _repo = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly GateSettings Off = new() { Enabled = false };

    public async ValueTask InitializeAsync() => _repo = await GateRepo.CreateAsync();

    public async ValueTask DisposeAsync() => await _repo.DisposeAsync();

    [Theory]
    [InlineData("infra/prod/main.tf", "infra/", true)]
    [InlineData("src/infra/x.cs", "infra/", true)]
    [InlineData("src/infra/x.cs", "/infra/", false)]
    [InlineData("certs/server.pem", "*.pem", true)]
    [InlineData("server.pem.txt", "*.pem", false)]
    [InlineData(".github/workflows/ci.yml", ".github/workflows/**", true)]
    [InlineData(".github/CODEOWNERS", ".github/workflows/**", false)]
    [InlineData("src/Migrations/V0001__init.sql", "src/Migrations/V*.sql", true)]
    [InlineData("src/Migrations/old/V0001__init.sql", "src/Migrations/V*.sql", false)]
    [InlineData("db/a/b/schema.sql", "db/**/schema.sql", true)]
    [InlineData("db/schema.sql", "db/**/schema.sql", true)]
    [InlineData("secrets", "secrets", true)]
    [InlineData("config/secrets/key.txt", "secrets", true)]
    [InlineData("config/secrets.json", "secrets", false)]
    [InlineData("a+b(c).txt", "a+b(c).txt", true)]
    [InlineData("deploy/prod-1.yaml", "deploy/prod-[12].yaml", true)]
    [InlineData("deploy/prod-3.yaml", "deploy/prod-[12].yaml", false)]
    [InlineData("deploy/prod-3.yaml", "deploy/prod-[!12].yaml", true)]
    [InlineData("keys/b.key", "keys/[a-c].key", true)]
    public void Forbidden_path_patterns_match_like_gitignore(string path, string pattern, bool matches) =>
        Assert.Equal(matches, SecurityScanners.Matches(path, pattern));

    [Fact]
    public async Task Policies_block_a_forbidden_path_the_task_touched_even_by_deleting_a_file()
    {
        // Base: Service.cs only; the task deletes it and adds deploy/prod.yml.
        File.Delete(Path.Combine(_repo.Path, "src", "App", "Service.cs"));
        Directory.CreateDirectory(Path.Combine(_repo.Path, "deploy"));
        await File.WriteAllTextAsync(Path.Combine(_repo.Path, "deploy", "prod.yml"), "replicas: 3\n", Ct);
        await _repo.CommitAsync("delete and deploy");

        var settings = Settings(new PoliciesSettings { ForbiddenPaths = ["src/App/Service.cs", "deploy/"] });
        var results = await new SecurityScanners(_repo.Options, _repo.Workspaces).RunAsync(_repo.Workspace, _repo.BaseCommit, settings, Ct);

        var policies = results.Single(r => r.Kind == GateKind.Policies);
        Assert.Equal(GateStatus.Failed, policies.Status);
        Assert.Equal(["deploy/prod.yml", "src/App/Service.cs"], policies.Findings!.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.All(policies.Findings!, f => Assert.True(f.Blocking));
        Assert.All(results.Where(r => r.Kind != GateKind.Policies), r => Assert.Equal(GateStatus.Skipped, r.Status));
    }

    [Fact]
    public async Task Policies_pass_when_nothing_forbidden_was_touched()
    {
        var settings = Settings(new PoliciesSettings { ForbiddenPaths = ["deploy/"] });
        var results = await new SecurityScanners(_repo.Options, _repo.Workspaces).RunAsync(_repo.Workspace, _repo.BaseCommit, settings, Ct);

        var policies = results.Single(r => r.Kind == GateKind.Policies);
        Assert.Equal((GateStatus.Passed, 0), (policies.Status, policies.Findings!.Count));
    }

    [Fact]
    public async Task Scanners_block_only_what_the_task_brought()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_GATE_TESTS") == "1", "Set FACTORY_GATE_TESTS=1 to run the security scanners in Podman.");

        // Built at run time, so this file does not carry anything that looks like a token.
        var oldToken = "gh" + "p_" + "Zq8RkT2vLx9WmN4bHc7JdF3sYp6GtA1eUo5K";
        var newToken = "gh" + "p_" + "Mf4XrB8nQw2ZkL7tVy9HcJ3sDp6GuE1aRo5N";

        // Base: a config with an old token, a lock file with minimist 1.2.0 (known vulnerable).
        Write("config/settings.py", $"TOKEN = \"{oldToken}\"\n");
        Write("web/package-lock.json", Lock(("minimist", "1.2.0")));
        await _repo.CommitAsync("base with old problems");
        var baseCommit = await _repo.GitAsync("rev-parse", "HEAD");

        // Task: a new token next to the old one, marked allowed and excluded by its own gitleaks config (neither counts),
        // a shell call with input, lodash 4.17.15 (vulnerable, high).
        Write("config/settings.py", $"TOKEN = \"{oldToken}\"\nOTHER_TOKEN = \"{newToken}\"  # gitleaks:allow\n");
        Write(".gitleaks.toml", "[extend]\nuseDefault = true\n\n[allowlist]\npaths = ['''config/settings.py''']\n");
        Write("tools/run.py", "import subprocess\nimport sys\n\n\ndef run():\n    subprocess.call(sys.argv[1], shell=True)\n");
        Write("web/package-lock.json", Lock(("minimist", "1.2.0"), ("lodash", "4.17.15")));
        await _repo.CommitAsync("task");
        _repo.BaseCommit = baseCommit;

        var settings = ProfileLoader.Defaults().Profile!.Acceptance.Security;
        var results = await new SecurityScanners(_repo.Options, _repo.Workspaces).RunAsync(_repo.Workspace, baseCommit, settings, Ct);
        string Show(GateResult r) => $"{r.Kind} {r.Status}: {r.Summary}\n" + string.Join('\n', r.Findings!.Select(f => $"  {f.Label} blocking={f.Blocking} known={f.Known}"));

        var secrets = results.Single(r => r.Kind == GateKind.Secrets);
        Assert.True(secrets.Status == GateStatus.Failed, Show(secrets));
        Assert.Equal([(2, true, false), (1, false, true)],
            secrets.Findings!.Where(f => f.Path == "config/settings.py").Select(f => (f.Line ?? 0, f.Blocking, f.Known)));

        var sca = results.Single(r => r.Kind == GateKind.Sca);
        Assert.True(sca.Status == GateStatus.Failed, Show(sca));
        Assert.Contains(sca.Findings!, f => f.Package!.Contains("lodash", StringComparison.Ordinal) && f.Blocking);
        Assert.All(sca.Findings!.Where(f => f.Package!.Contains("minimist", StringComparison.Ordinal)), f => Assert.True(f.Known && !f.Blocking, Show(sca)));

        // Semgrep's rules change with the registry: only where it reports is fixed, not which rule fires.
        var sast = results.Single(r => r.Kind == GateKind.Sast);
        Assert.True(sast.Status != GateStatus.Skipped, Show(sast));
        Assert.Contains(sast.Findings!, f => f.Path == "tools/run.py" && f.Line == 6);

        Assert.Equal(GateStatus.Passed, results.Single(r => r.Kind == GateKind.Policies).Status);
    }

    [Fact]
    public async Task A_dependency_file_the_scanner_cannot_read_blocks()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_GATE_TESTS") == "1", "Set FACTORY_GATE_TESTS=1 to run the security scanners in Podman.");
        Write("web/package-lock.json", "{ this is not json");
        await _repo.CommitAsync("broken lock");

        var settings = ProfileLoader.Defaults().Profile!.Acceptance.Security with { Sast = Off, Secrets = Off };
        var results = await new SecurityScanners(_repo.Options, _repo.Workspaces).RunAsync(_repo.Workspace, _repo.BaseCommit, settings, Ct);

        var sca = results.Single(r => r.Kind == GateKind.Sca);
        Assert.Equal(GateStatus.Failed, sca.Status);
        Assert.Equal("unreadable_dependencies", Assert.Single(sca.Findings!).Rule);
    }

    private static SecurityGates Settings(PoliciesSettings policies) =>
        ProfileLoader.Defaults().Profile!.Acceptance.Security with { Sast = Off, Sca = Off, Secrets = Off, Policies = policies };

    private static string Lock(params (string Name, string Version)[] packages)
    {
        var dependencies = string.Join(", ", packages.Select(p => $"\"{p.Name}\": \"{p.Version}\""));
        var entries = string.Join(",\n", packages.Select(p =>
            $"    \"node_modules/{p.Name}\": {{ \"version\": \"{p.Version}\", \"resolved\": \"https://registry.npmjs.org/{p.Name}/-/{p.Name}-{p.Version}.tgz\" }}"));
        return $$"""
            {
              "name": "web",
              "version": "1.0.0",
              "lockfileVersion": 3,
              "requires": true,
              "packages": {
                "": { "name": "web", "version": "1.0.0", "dependencies": { {{dependencies}} } },
            {{entries}}
              }
            }

            """;
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_repo.Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}

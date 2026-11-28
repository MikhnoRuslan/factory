using Factory.Api.Startup;

namespace Factory.Api.Tests;

public sealed class EnvironmentCheckTests : IDisposable
{
    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), "factory-check-" + Guid.NewGuid().ToString("N"));
    private readonly FakeProbe _probe = new();

    public EnvironmentCheckTests()
    {
        _probe.Answer("git --version", 0, "git version 2.56.1.windows.1");
        _probe.Answer("podman --version", 0, "podman version 4.8.3");
        _probe.Answer("podman info", 0, "host: ...");
        _probe.Answer(
            "podman compose version",
            0,
            "\u001b[4m>>>> Executing external compose provider\npodman version 4.8.3\npodman-compose version 1.6.0\n\u001b[0m");
        _probe.Answer("claude --version", 0, "2.1.332 (Claude Code)");
        _probe.Answer("codex --version", 0, "codex-cli 0.172.0");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Everything_in_place_passes()
    {
        Directory.CreateDirectory(Path.Combine(_dataDirectory, "claude"));
        Directory.CreateDirectory(Path.Combine(_dataDirectory, "codex"));

        var results = await RunAsync();

        Assert.All(results, r => Assert.Equal(CheckSeverity.Ok, r.Severity));
        Assert.Contains(results, r => r is { Name: "claude", Message: "2.1.332" });
        Assert.Contains(results, r => r is { Name: "podman compose", Message: "podman-compose version 1.6.0" });
    }

    [Fact]
    public async Task Missing_tool_is_an_error_with_an_install_hint()
    {
        _probe.Missing("codex");

        var codex = Assert.Single(await RunAsync(), r => r.Name == "codex");

        Assert.Equal(CheckSeverity.Error, codex.Severity);
        Assert.Contains("not on PATH", codex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2.1.200 (Claude Code)")]
    [InlineData("3.0.0 (Claude Code)")]
    public async Task Version_outside_the_range_is_an_error(string output)
    {
        _probe.Answer("claude --version", 0, output);

        var claude = Assert.Single(await RunAsync(), r => r.Name == "claude");

        Assert.Equal(CheckSeverity.Error, claude.Severity);
        Assert.Contains("from 2.1.332 up to, not including, 3.0.0", claude.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stopped_podman_machine_is_an_error_that_says_how_to_start_it()
    {
        _probe.Answer("podman info", 125, "Cannot connect to Podman");

        var service = Assert.Single(await RunAsync(), r => r.Name == "podman service");

        Assert.Equal(CheckSeverity.Error, service.Severity);
        Assert.Contains("podman machine start", service.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_compose_is_an_error()
    {
        _probe.Answer("podman compose version", 1, "Error: looking up compose provider failed");

        Assert.Equal(CheckSeverity.Error, Assert.Single(await RunAsync(), r => r.Name == "podman compose").Severity);
    }

    [Fact]
    public async Task Missing_agent_profile_is_a_warning_with_the_login_command()
    {
        var profile = Assert.Single(await RunAsync(), r => r.Name == "claude profile");

        Assert.Equal(CheckSeverity.Warning, profile.Severity);
        Assert.Contains($"CLAUDE_CONFIG_DIR={Path.Combine(_dataDirectory, "claude")} claude", profile.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_only_run_creates_nothing()
    {
        var results = await new EnvironmentCheck(_probe, new FactoryOptions { DataDirectory = _dataDirectory }, readOnly: true).RunAsync(Ct);

        Assert.False(Directory.Exists(_dataDirectory));
        Assert.Contains(results, r => r is { Name: "data directory", Severity: CheckSeverity.Ok });
    }

    [Fact]
    public async Task Output_without_a_version_is_an_error()
    {
        _probe.Answer("git --version", 0, "command not recognised");

        Assert.Equal(CheckSeverity.Error, Assert.Single(await RunAsync(), r => r.Name == "git").Severity);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDirectory))
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
    }

    private Task<IReadOnlyList<CheckResult>> RunAsync() =>
        new EnvironmentCheck(_probe, new FactoryOptions { DataDirectory = _dataDirectory }).RunAsync(Ct);

    private sealed class FakeProbe : IToolProbe
    {
        private readonly Dictionary<string, ProbeResult?> _answers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _missing = new(StringComparer.Ordinal);

        public void Answer(string commandLine, int exitCode, string output) => _answers[commandLine] = new ProbeResult(exitCode, output);

        public void Missing(string command) => _missing.Add(command);

        public Task<ProbeResult?> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            if (_missing.Contains(command))
            {
                return Task.FromResult<ProbeResult?>(null);
            }

            var key = string.Join(' ', [command, .. arguments]);
            return Task.FromResult(_answers.TryGetValue(key, out var answer)
                ? answer
                : throw new InvalidOperationException($"Unexpected probe: {key}"));
        }
    }
}

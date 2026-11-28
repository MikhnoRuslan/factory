using System.Diagnostics;
using System.Text.Json;
using AgentRunner.Poc;
using AgentRunner.Poc.Agents;

// Usage: dotnet run -- [all|claude|codex|cancel] [--claude-config-dir <dir>]
var scenario = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "all";
var claudeConfigDir = OptionValue(args, "--claude-config-dir");

var runRoot = Path.Combine(AppContext.BaseDirectory, "runs", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
Directory.CreateDirectory(runRoot);
var schemaPath = Path.Combine(AppContext.BaseDirectory, "schemas", "step-result.schema.json");
var validator = StepResultValidator.FromFile(schemaPath);
const string task = "Fix the bug in Calc.cs so Add returns the sum. Then report the result.";

var claude = new ClaudeCodeBackend(configDir: claudeConfigDir);
var codex = new CodexBackend(CodexBackend.DefaultExecutable);
var reports = new List<string>();

if (scenario is "all" or "claude")
{
    reports.Add(await RunFixScenario(claude, "sonnet", "low"));
}

if (scenario is "all" or "codex")
{
    reports.Add(await RunFixScenario(codex, "gpt-6.2-sol", "low"));
}

if (scenario is "all" or "cancel")
{
    reports.Add(await RunTimeoutScenario(claude, "sonnet"));
    reports.Add(await RunTimeoutScenario(codex, "gpt-6.2-sol"));
}

Console.WriteLine();
Console.WriteLine("==================== SUMMARY ====================");
reports.ForEach(Console.WriteLine);
Console.WriteLine($"Raw logs: {runRoot}");
return;

async Task<string> RunFixScenario(IAgentBackend backend, string model, string effort)
{
    var workDir = Fixture.Create(Path.Combine(runRoot, backend.Name, "repo"));
    var request = new AgentRequest(
        workDir, task, model, effort, schemaPath,
        RulesFilePath: Path.Combine(workDir, "AGENTS.md"),
        Timeout: TimeSpan.FromMinutes(10),
        LogPath: Path.Combine(runRoot, backend.Name, "stream.jsonl"));

    Console.WriteLine($"> {backend.Name}: running ({model}, effort {effort})...");
    var result = await backend.RunAsync(request, CancellationToken.None);
    foreach (var e in result.Events)
    {
        Console.WriteLine($"  [{e.Kind}] {OneLine(e.Text)}");
    }

    var (schemaValid, schemaError) = validator.Validate(result.StructuredOutput);
    var marker = result.StructuredOutput?.TryGetProperty("rules_marker", out var m) == true ? m.GetString() : null;
    var changed = Fixture.ChangedFiles(workDir);
    var fixedCode = File.ReadAllText(Path.Combine(workDir, "Calc.cs")).Contains("a + b");

    return $"""
            --- {backend.Name} ({model}, {effort})
              outcome        : {result.Outcome} (exit {result.ExitCode}) in {result.Duration.TotalSeconds:F1}s
              auth / model   : {result.AuthSource ?? "n/a"} / {result.Model}
              schema valid   : {schemaValid}{(schemaError is null ? "" : $" ({schemaError})")}
              AGENTS.md rule : {(marker == Fixture.RulesMarker ? "picked up" : $"NOT picked up ({marker})")}
              code fixed     : {fixedCode}; git changed: [{string.Join(", ", changed)}]
              tokens         : in {result.Usage.Input}, cache read {result.Usage.CachedRead}, cache write {result.Usage.CacheWrite}, out {result.Usage.Output}
              equiv. cost    : {(result.EquivalentCostUsd is { } c ? $"${c:F4} (list price, not billed on subscription)" : "n/a")}
              rate limit     : {FormatRateLimit(result.RateLimit)}
              error          : {result.Error ?? "-"}
              structured     : {(result.StructuredOutput is { } s ? JsonSerializer.Serialize(s) : "-")}
            """;
}

async Task<string> RunTimeoutScenario(IAgentBackend backend, string model)
{
    var dir = Path.Combine(runRoot, $"timeout-{backend.Name}");
    var workDir = Fixture.Create(Path.Combine(dir, "repo"));
    var request = new AgentRequest(
        workDir,
        "Read Calc.cs, then write a very detailed 5000-word design document about calculators into DESIGN.md.",
        model, "low", schemaPath, null,
        Timeout: TimeSpan.FromSeconds(15),
        LogPath: Path.Combine(dir, "stream.jsonl"));

    Console.WriteLine($"> {backend.Name}: timeout scenario (15s)...");
    var before = AgentProcesses();
    var stopwatch = Stopwatch.StartNew();
    var result = await backend.RunAsync(request, CancellationToken.None);
    stopwatch.Stop();
    await Task.Delay(1000);
    var leaked = AgentProcesses().Except(before).ToList();

    return $"""
            --- timeout / kill tree ({backend.Name})
              outcome        : {result.Outcome} after {stopwatch.Elapsed.TotalSeconds:F1}s
              leaked procs   : {(leaked.Count == 0 ? "none" : string.Join(", ", leaked))}
            """;
}

static HashSet<int> AgentProcesses() =>
    Process.GetProcesses()
        .Where(p => p.ProcessName is "claude" or "node" or "codex")
        .Select(p => p.Id)
        .ToHashSet();

static string FormatRateLimit(RateLimitInfo? info) =>
    info is null
        ? "not reported"
        : $"{info.Status}, 5h window {info.FiveHourUtilization:P0}, 7d window {info.SevenDayUtilization:P0}";

static string OneLine(string text)
{
    var flat = text.ReplaceLineEndings(" ");
    return flat.Length > 160 ? flat[..160] + "..." : flat;
}

static string? OptionValue(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

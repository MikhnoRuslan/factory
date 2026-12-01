using Factory.Verification.Gates;
using Factory.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Factory.Verification.Tests.Gates;

/// <summary>
/// A repository with a base commit and a task commit on top, plus scripts that act like test tools: they write JUnit,
/// cobertura and Stryker reports into the gate's results folder. Commands call them through pwsh on every OS.
/// </summary>
public sealed class GateRepo : IAsyncDisposable
{
    /// <summary>
    /// <c>-Failed a,b -Passed c</c>: JUnit results of class T; exits 1 when something failed. <c>-Record</c> keeps the
    /// test filter it got; <c>-Count</c> appends a line per run; <c>-Exit</c> forces the exit code and writes nothing;
    /// <c>-RetryPassed</c> is what a filtered run (the retry) reports as passed instead.
    /// </summary>
    private const string GateScript = """
        param([string]$Results, [string]$Failed = '', [string]$Passed = '', [int]$Exit = -1, [string]$Record = '', [string]$Count = '', [string]$RetryPassed = '')
        if ($Record) { Set-Content -Path $Record -Value $env:FACTORY_TEST_FILTER }
        if ($Count) { Add-Content -Path $Count -Value 'run' }
        if ($Exit -ge 0) { exit $Exit }
        if ($PSBoundParameters.ContainsKey('RetryPassed') -and $env:FACTORY_TEST_FILTER) { $Failed = ''; $Passed = $RetryPassed }
        $cases = @()
        foreach ($n in ($Passed -split ',' | Where-Object { $_ })) { $cases += "<testcase classname='T' name='$n' />" }
        foreach ($n in ($Failed -split ',' | Where-Object { $_ })) { $cases += "<testcase classname='T' name='$n'><failure /></testcase>" }
        Set-Content -Path (Join-Path $Results 'junit.xml') -Value "<testsuite>$($cases -join '')</testsuite>"
        if ($Failed) { exit 1 }
        """;

    /// <summary>Fails test T.Flaky the first time it runs and passes it afterwards; keeps the filter of the second run.</summary>
    private const string FlakyScript = """
        param([string]$Results)
        $marker = Join-Path $PSScriptRoot 'flaky.marker'
        if (Test-Path $marker) {
          Set-Content -Path (Join-Path $PSScriptRoot 'flaky.filter') -Value $env:FACTORY_TEST_FILTER
          Set-Content -Path (Join-Path $Results 'junit.xml') -Value "<testsuite><testcase classname='T' name='Flaky' /></testsuite>"
          exit 0
        }
        New-Item -ItemType File -Path $marker | Out-Null
        Set-Content -Path (Join-Path $Results 'junit.xml') -Value "<testsuite><testcase classname='T' name='Flaky'><failure /></testcase><testcase classname='T' name='Stable' /></testsuite>"
        exit 1
        """;

    /// <summary>Cobertura for src/App/Service.cs: the given lines hit once, the others in <c>-Missed</c> never.</summary>
    private const string CoverScript = """
        param([string]$Results, [string]$Hit = '', [string]$Missed = '')
        $file = Join-Path (Split-Path (Split-Path (Split-Path $Results))) 'src/App/Service.cs'
        $lines = @()
        foreach ($l in ($Hit -split ',' | Where-Object { $_ })) { $lines += "<line number='$l' hits='1' />" }
        foreach ($l in ($Missed -split ',' | Where-Object { $_ })) { $lines += "<line number='$l' hits='0' />" }
        $xml = "<coverage><packages><package><classes><class filename='$file'><lines>$($lines -join '')</lines></class></classes></package></packages></coverage>"
        New-Item -ItemType Directory -Path (Join-Path $Results 'run') -Force | Out-Null
        Set-Content -Path (Join-Path $Results 'run/coverage.cobertura.xml') -Value $xml
        """;

    /// <summary>A Stryker JSON report for src/App/Service.cs: <c>-Killed</c> and <c>-Survived</c> list mutant lines.</summary>
    private const string MutateScript = """
        param([string]$Results, [string]$Killed = '', [string]$Survived = '')
        $file = (Join-Path (Split-Path (Split-Path (Split-Path $Results))) 'src/App/Service.cs').Replace('\', '\\')
        $mutants = @()
        foreach ($l in ($Killed -split ',' | Where-Object { $_ })) { $mutants += "{ ""status"": ""Killed"", ""mutatorName"": ""m"", ""replacement"": ""r"", ""location"": { ""start"": { ""line"": $l } } }" }
        foreach ($l in ($Survived -split ',' | Where-Object { $_ })) { $mutants += "{ ""status"": ""Survived"", ""mutatorName"": ""Equality"", ""replacement"": ""a != b"", ""location"": { ""start"": { ""line"": $l } } }" }
        New-Item -ItemType Directory -Path (Join-Path $Results 'reports') -Force | Out-Null
        Set-Content -Path (Join-Path $Results 'reports/mutation-report.json') -Value "{ ""files"": { ""$file"": { ""mutants"": [ $($mutants -join ',') ] } } }"
        """;

    private readonly GitRunner _git = new();

    private GateRepo(string root)
    {
        Root = root;
        Path = System.IO.Path.Combine(root, "repo");
        Options = new VerificationOptions { Instance = "t" + Guid.NewGuid().ToString("N")[..8], DockerHost = "unix:///tmp/none.sock", DataDirectory = System.IO.Path.Combine(root, "data") };
        Workspaces = new WorkspaceManager(new WorkspaceOptions { Root = System.IO.Path.Combine(root, "factory") });
        Services = new TestServices(Options, NullLogger<TestServices>.Instance);
        Environment = new AcceptanceEnvironment(Options, Services, NullLogger<AcceptanceEnvironment>.Instance);
        Gates = new AcceptanceGates(Options, Environment, Workspaces);
    }

    public string Root { get; }

    public string Path { get; }

    public string BaseCommit { get; set; } = "";

    public VerificationOptions Options { get; }

    public WorkspaceManager Workspaces { get; }

    public TestServices Services { get; }

    public AcceptanceEnvironment Environment { get; }

    public AcceptanceGates Gates { get; }

    public TaskWorkspace Workspace => new(1, 5, Path, "factory/5", BaseCommit);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Base: Service.cs with lines 1-5. Task: lines 6-9 added, and a test file.</summary>
    public static async Task<GateRepo> CreateAsync()
    {
        var repo = new GateRepo(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "factory-gates-" + Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(System.IO.Path.Combine(repo.Path, "src", "App"));
        Directory.CreateDirectory(System.IO.Path.Combine(repo.Path, "tools"));
        await File.WriteAllTextAsync(System.IO.Path.Combine(repo.Path, "tools", "gate.ps1"), GateScript, Ct);
        await File.WriteAllTextAsync(System.IO.Path.Combine(repo.Path, "tools", "flaky.ps1"), FlakyScript, Ct);
        await File.WriteAllTextAsync(System.IO.Path.Combine(repo.Path, "tools", "cover.ps1"), CoverScript, Ct);
        await File.WriteAllTextAsync(System.IO.Path.Combine(repo.Path, "tools", "mutate.ps1"), MutateScript, Ct);
        await File.WriteAllTextAsync(System.IO.Path.Combine(repo.Path, "src", "App", "Service.cs"), "class Service\n{\n    int A() => 1;\n    int B() => 2;\n}\n", Ct);
        await repo.GitAsync("init", "--quiet", "--initial-branch=main");
        await repo.CommitAsync("base");
        repo.BaseCommit = await repo.GitAsync("rev-parse", "HEAD");

        await File.WriteAllTextAsync(System.IO.Path.Combine(repo.Path, "src", "App", "Service.cs"),
            "class Service\n{\n    int A() => 1;\n    int B() => 2;\n}\nclass Export\n{\n    int C() => 3;\n}\n", Ct);
        Directory.CreateDirectory(System.IO.Path.Combine(repo.Path, "tests", "App.Tests"));
        await File.WriteAllTextAsync(System.IO.Path.Combine(repo.Path, "tests", "App.Tests", "ExportTests.cs"), "class ExportTests { }\n", Ct);
        await repo.CommitAsync("task");
        return repo;
    }

    /// <summary>A command running one of the scripts with these arguments.</summary>
    public static string Tool(string script, string arguments = "") =>
        $"pwsh -NoProfile -NonInteractive -File tools/{script}.ps1 -Results {{results}} {arguments}";

    public async Task<PreparedEnvironment> PreparedAsync() =>
        new(PreparationStatus.Ready, [], [], null, null, await Environment.VariablesAsync(null, Ct));

    public Task<string> GitAsync(params string[] arguments) => _git.RunAsync(Path, arguments, Ct);

    public async Task CommitAsync(string message)
    {
        await GitAsync("add", "--all");
        await GitAsync("-c", "user.name=dev", "-c", "user.email=dev@example.com", "commit", "--quiet", "-m", message);
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is not worth failing a test for.
        }

        return ValueTask.CompletedTask;
    }
}

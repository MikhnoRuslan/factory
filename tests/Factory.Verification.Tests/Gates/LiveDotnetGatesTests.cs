using Factory.Domain.Profiles;
using Factory.Verification.Gates;

namespace Factory.Verification.Tests.Gates;

/// <summary>
/// The default .NET gates on a real solution (T-016): restore and build detected from the stack, <c>dotnet test</c>
/// with TRX and cobertura, Stryker with <c>--since</c> on the base commit, new-line coverage and the mutation score
/// on changed lines as in PoC-4. Needs the .NET SDK, the cached test packages and <c>dotnet-stryker</c>; takes
/// minutes, so it runs only with <c>FACTORY_GATE_TESTS=1</c>.
/// </summary>
public sealed class LiveDotnetGatesTests : IAsyncLifetime
{
    private const string Calc = """
        namespace Calc;

        public static class Numbers
        {
            public static int Add(int a, int b) => a + b;
        }

        """;

    private const string CalcWithMax = """
        namespace Calc;

        public static class Numbers
        {
            public static int Add(int a, int b) => a + b;

            public static int Max(int a, int b)
            {
                if (a > b)
                {
                    return a;
                }

                return b;
            }
        }

        """;

    private GateRepo _repo = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _repo = await GateRepo.CreateAsync();
        if (Environment.GetEnvironmentVariable("FACTORY_GATE_TESTS") != "1")
        {
            return;
        }

        // A solution with a library and its xunit tests (VSTest) on the base commit; the task adds Max, half tested.
        Write("src/Calc/Calc.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup>
            </Project>
            """);
        Write("src/Calc/Numbers.cs", Calc);
        Write("tests/Calc.Tests/Calc.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.8.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
              </ItemGroup>
              <ItemGroup><ProjectReference Include="..\..\src\Calc\Calc.csproj" /><Using Include="Xunit" /></ItemGroup>
            </Project>
            """);
        Write("tests/Calc.Tests/NumbersTests.cs", """
            namespace Calc.Tests;

            public class NumbersTests
            {
                [Fact]
                public void Add_sums() => Assert.Equal(3, Numbers.Add(1, 2));
            }

            """);
        await DotnetAsync("new", "sln", "--name", "Calc", "--format", "sln");
        await DotnetAsync("sln", "Calc.sln", "add", "src/Calc/Calc.csproj", "tests/Calc.Tests/Calc.Tests.csproj");
        Write(".gitignore", "bin/\nobj/\n");
        await _repo.CommitAsync("calc");
        var baseCommit = await _repo.GitAsync("rev-parse", "HEAD");

        Write("src/Calc/Numbers.cs", CalcWithMax);
        Write("tests/Calc.Tests/NumbersTests.cs", """
            namespace Calc.Tests;

            public class NumbersTests
            {
                [Fact]
                public void Add_sums() => Assert.Equal(3, Numbers.Add(1, 2));

                [Fact]
                public void Max_of_smaller_and_larger() => Assert.Equal(2, Numbers.Max(1, 2));
            }

            """);
        await _repo.CommitAsync("max");
        _repo.BaseCommit = baseCommit;
    }

    public async ValueTask DisposeAsync() => await _repo.DisposeAsync();

    [Fact]
    public async Task Default_gates_measure_the_task_like_poc_4()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FACTORY_GATE_TESTS") == "1", "Set FACTORY_GATE_TESTS=1 to run the .NET gates for real.");
        var profile = ProfileLoader.Defaults().Profile!;
        var tests = profile.Acceptance.Tests with { Lint = new GateSettings { Enabled = false } };

        await using var prepared = await _repo.Environment.PrepareAsync(_repo.Workspace, null, _repo.Services.ProjectName(5), Ct);
        Assert.True(prepared.Status == PreparationStatus.Ready, prepared.Error + string.Join('\n', prepared.Build.Select(b => b.Output)));
        var results = await _repo.Gates.RunAsync(_repo.Workspace, prepared, tests, new GateRun(GatePurpose.Acceptance, _repo.BaseCommit), Ct);

        var unit = results.Single(r => r.Kind == GateKind.Unit);
        Assert.True(unit.Status == GateStatus.Passed, unit.Summary + unit.Output);
        Assert.Equal("2 tests", unit.Summary);

        // Max: the branch returning a is never taken.
        var coverage = results.Single(r => r.Kind == GateKind.Coverage);
        Assert.True(coverage.Score is > 0 and < 100, coverage.Summary + coverage.Output);
        Assert.Equal(["src/Calc/Numbers.cs"], coverage.Failed);

        // a > b → a >= b survives Max(1, 2); only mutants of Max count, Add is old code.
        var mutation = results.Single(r => r.Kind == GateKind.Mutation);
        Assert.True(mutation.Score is > 0 and < 100, mutation.Summary + mutation.Output);
        Assert.NotEmpty(mutation.Escaped!);
        Assert.All(mutation.Escaped!, m => Assert.Equal("src/Calc/Numbers.cs", m.Path));
        Assert.All(mutation.Escaped!, m => Assert.InRange(m.Line, 7, 15));
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_repo.Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private async Task DotnetAsync(params string[] arguments)
    {
        var run = await _repo.Environment.RunAsync(_repo.Workspace, "dotnet " + string.Join(' ', arguments), new Dictionary<string, string?>(), TimeSpan.FromMinutes(5), Ct);
        Assert.True(run.Succeeded, run.Output);
    }
}

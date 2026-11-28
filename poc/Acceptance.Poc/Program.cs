using System.Diagnostics;
using Acceptance.Poc;

// Usage:
//   dotnet run -- diffcov  <repo> <base> <head> <cobertura.xml>
//   dotnet run -- mutscore <repo> <base> <head> <stryker mutation-report.json>
if (args is not [var command and ("diffcov" or "mutscore"), var repo, var baseRef, var headRef, var report])
{
    Console.WriteLine("usage: diffcov|mutscore <repo> <base> <head> <report>");
    return 2;
}

var diff = Git(repo, "diff", "-U0", baseRef, headRef, "--", "*.cs");
var changed = DiffCoverage.ParseUnifiedDiff(diff);

if (command == "mutscore")
{
    await using var json = File.OpenRead(report);
    var mutation = DiffMutationScore.Compute(json, Path.GetFullPath(repo), changed);
    Console.WriteLine($"Mutants in changed lines: killed {mutation.Killed}, timeout {mutation.Timeout}, survived {mutation.Survived}, no coverage {mutation.NoCoverage}");
    Console.WriteLine(mutation.Percent is { } score ? $"Diff mutation score: {score:F1}%" : "Diff mutation score: no mutants in changed lines");
    Console.WriteLine("Escaped mutants (feedback for the fix loop):");
    foreach (var m in mutation.Escaped)
    {
        Console.WriteLine($"  {m.Path}:{m.Line} {m.Status,-10} {m.Mutator} -> {m.Replacement.ReplaceLineEndings(" ")}");
    }

    return 0;
}

await using var xml = File.OpenRead(report);
var coverage = DiffCoverage.ParseCobertura(xml, repo);

// Only production code counts: tests are not measured for their own coverage.
var result = DiffCoverage.Compute(changed, coverage, path => !path.StartsWith("test/", StringComparison.OrdinalIgnoreCase));

Console.WriteLine($"{"file",-90} changed  exec  covered");
foreach (var f in result.Files)
{
    Console.WriteLine($"{f.Path,-90} {f.ChangedLines,7} {f.ExecutableChangedLines,5} {f.CoveredChangedLines,8}");
}

Console.WriteLine();
Console.WriteLine(result.Percent is { } p
    ? $"New-line coverage: {result.Covered}/{result.Executable} = {p:F1}%"
    : "New-line coverage: no executable changed lines");
return 0;

static string Git(string repo, params string[] args)
{
    var psi = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, UseShellExecute = false };
    foreach (var a in args)
    {
        psi.ArgumentList.Add(a);
    }

    using var p = Process.Start(psi)!;
    var output = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    return output;
}

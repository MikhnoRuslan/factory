using System.Text.Json;

namespace Acceptance.Poc;

public sealed record SurvivedMutant(string Path, int Line, string Status, string Mutator, string Replacement);

public sealed record DiffMutationResult(int Killed, int Timeout, int Survived, int NoCoverage, IReadOnlyList<SurvivedMutant> Escaped)
{
    public int Detected => Killed + Timeout;
    public int Total => Detected + Survived + NoCoverage;
    public double? Percent => Total == 0 ? null : 100.0 * Detected / Total;
}

/// <summary>
/// Mutation score limited to the lines changed by the task. Stryker's --since mutates whole changed files,
/// so its own score also punishes the task for untouched legacy code in those files.
/// Escaped mutants are what the fix loop gets as feedback.
/// </summary>
public static class DiffMutationScore
{
    public static DiffMutationResult Compute(Stream strykerJson, string repoRoot, Dictionary<string, SortedSet<int>> changed)
    {
        var root = repoRoot.Replace('\\', '/').TrimEnd('/') + "/";
        using var doc = JsonDocument.Parse(strykerJson);
        int killed = 0, timeout = 0, survived = 0, noCoverage = 0;
        var escaped = new List<SurvivedMutant>();

        foreach (var file in doc.RootElement.GetProperty("files").EnumerateObject())
        {
            var path = file.Name.Replace('\\', '/');
            var rel = path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path[root.Length..] : path;
            if (!changed.TryGetValue(rel, out var lines))
            {
                continue;
            }

            foreach (var mutant in file.Value.GetProperty("mutants").EnumerateArray())
            {
                var line = mutant.GetProperty("location").GetProperty("start").GetProperty("line").GetInt32();
                if (!lines.Contains(line))
                {
                    continue;
                }

                var status = mutant.GetProperty("status").GetString();
                switch (status)
                {
                    case "Killed": killed++; break;
                    case "Timeout": timeout++; break;
                    case "Survived": survived++; break;
                    case "NoCoverage": noCoverage++; break;
                    default: continue;
                }

                if (status is "Survived" or "NoCoverage")
                {
                    escaped.Add(new SurvivedMutant(rel, line, status,
                        mutant.TryGetProperty("mutatorName", out var m) ? m.GetString() ?? "" : "",
                        mutant.TryGetProperty("replacement", out var r) ? r.GetString() ?? "" : ""));
                }
            }
        }

        return new DiffMutationResult(killed, timeout, survived, noCoverage, escaped);
    }
}

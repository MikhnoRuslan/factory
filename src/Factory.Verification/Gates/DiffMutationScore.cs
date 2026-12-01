using System.Text.Json;

namespace Factory.Verification.Gates;

public sealed record SurvivedMutant(string Path, int Line, string Status, string Mutator, string Replacement);

public sealed record DiffMutationResult(int Killed, int Timeout, int Survived, int NoCoverage, IReadOnlyList<SurvivedMutant> Escaped)
{
    public int Detected => Killed + Timeout;

    public int Total => Detected + Survived + NoCoverage;

    public double? Percent => Total == 0 ? null : 100.0 * Detected / Total;
}

/// <summary>
/// Mutation score limited to the lines the task changed (ADR-0011, PoC-4). Stryker's <c>--since</c> mutates whole
/// changed files, so its own score also punishes the task for untouched legacy code in them. Escaped mutants are what
/// the fix gets as feedback.
/// </summary>
public static class DiffMutationScore
{
    public static DiffMutationResult Compute(Stream strykerJson, string repoRoot, Dictionary<string, SortedSet<int>> changed)
    {
        var root = DiffCoverage.RootPrefix(repoRoot);
        using var document = JsonDocument.Parse(strykerJson);
        int killed = 0, timeout = 0, survived = 0, noCoverage = 0;
        var escaped = new List<SurvivedMutant>();

        foreach (var file in document.RootElement.GetProperty("files").EnumerateObject())
        {
            var path = DiffCoverage.Normalize(file.Name);
            var relative = path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path[root.Length..] : path;
            if (!changed.TryGetValue(relative, out var lines))
            {
                continue;
            }

            foreach (var mutant in file.Value.GetProperty("mutants").EnumerateArray())
            {
                // A mutant spanning several lines (a removed block) counts when any of them changed.
                var location = mutant.GetProperty("location");
                var line = location.GetProperty("start").GetProperty("line").GetInt32();
                var end = location.TryGetProperty("end", out var endLocation) && endLocation.TryGetProperty("line", out var endLine) ? endLine.GetInt32() : line;
                if (lines.GetViewBetween(line, Math.Max(line, end)).Count == 0)
                {
                    continue;
                }

                var status = mutant.GetProperty("status").GetString();
                switch (status)
                {
                    case "Killed":
                        killed++;
                        break;
                    case "Timeout":
                        timeout++;
                        break;
                    case "Survived":
                        survived++;
                        break;
                    case "NoCoverage":
                        noCoverage++;
                        break;
                    default:
                        continue;
                }

                if (status is "Survived" or "NoCoverage")
                {
                    escaped.Add(new SurvivedMutant(relative, line, status,
                        mutant.TryGetProperty("mutatorName", out var mutator) ? mutator.GetString() ?? "" : "",
                        mutant.TryGetProperty("replacement", out var replacement) ? replacement.GetString() ?? "" : ""));
                }
            }
        }

        return new DiffMutationResult(killed, timeout, survived, noCoverage, escaped);
    }
}

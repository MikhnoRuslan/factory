using System.Text.RegularExpressions;
using System.Xml;

namespace Acceptance.Poc;

public sealed record FileDiffCoverage(string Path, int ChangedLines, int ExecutableChangedLines, int CoveredChangedLines);

public sealed record DiffCoverageResult(IReadOnlyList<FileDiffCoverage> Files)
{
    public int Executable => Files.Sum(f => f.ExecutableChangedLines);
    public int Covered => Files.Sum(f => f.CoveredChangedLines);
    public double? Percent => Executable == 0 ? null : 100.0 * Covered / Executable;
}

/// <summary>
/// Coverage of new lines: which changed executable lines of a diff are hit by tests.
/// Executable = the line is instrumented in the cobertura report; changed = added or modified in the diff.
/// </summary>
public static partial class DiffCoverage
{
    [GeneratedRegex(@"^@@ -\d+(?:,\d+)? \+(?<start>\d+)(?:,(?<count>\d+))? @@")]
    private static partial Regex HunkHeader();

    /// <summary>Parses `git diff -U0` output into added/modified line numbers of the new file version.</summary>
    public static Dictionary<string, SortedSet<int>> ParseUnifiedDiff(string diff)
    {
        var result = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);
        SortedSet<int>? current = null;
        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("+++ "))
            {
                var path = line[4..];
                current = path == "/dev/null" ? null : result[Normalize(path.StartsWith("b/") ? path[2..] : path)] = [];
                continue;
            }

            var hunk = HunkHeader().Match(line);
            if (hunk.Success && current is not null)
            {
                var start = int.Parse(hunk.Groups["start"].Value);
                var count = hunk.Groups["count"].Success ? int.Parse(hunk.Groups["count"].Value) : 1;
                for (var i = 0; i < count; i++)
                {
                    current.Add(start + i);
                }
            }
        }

        return result;
    }

    /// <summary>Reads line hits per file (relative to the repo root). The same line can appear in several methods; max hits wins.</summary>
    public static Dictionary<string, Dictionary<int, int>> ParseCobertura(Stream xml, string repoRoot)
    {
        var root = Normalize(Path.GetFullPath(repoRoot)).TrimEnd('/') + "/";
        var result = new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<int, int>? current = null;
        using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (reader.Name == "class")
            {
                var file = Normalize(reader.GetAttribute("filename") ?? string.Empty);
                if (file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    file = file[root.Length..];
                }

                if (!result.TryGetValue(file, out current))
                {
                    current = result[file] = new Dictionary<int, int>();
                }
            }
            else if (reader.Name == "line" && current is not null
                     && int.TryParse(reader.GetAttribute("number"), out var number)
                     && int.TryParse(reader.GetAttribute("hits"), out var hits))
            {
                current[number] = Math.Max(current.GetValueOrDefault(number), hits);
            }
        }

        return result;
    }

    public static DiffCoverageResult Compute(
        Dictionary<string, SortedSet<int>> changed,
        Dictionary<string, Dictionary<int, int>> coverage,
        Func<string, bool> include)
    {
        var files = new List<FileDiffCoverage>();
        foreach (var (path, lines) in changed.Where(c => include(c.Key)).OrderBy(c => c.Key))
        {
            coverage.TryGetValue(path, out var hits);
            var executable = hits is null ? 0 : lines.Count(hits.ContainsKey);
            var covered = hits is null ? 0 : lines.Count(l => hits.TryGetValue(l, out var h) && h > 0);
            files.Add(new FileDiffCoverage(path, lines.Count, executable, covered));
        }

        return new DiffCoverageResult(files);
    }

    private static string Normalize(string path) => path.Replace('\\', '/');
}

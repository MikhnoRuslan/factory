using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace Factory.Verification.Gates;

public sealed record FileDiffCoverage(string Path, int ChangedLines, int ExecutableChangedLines, int CoveredChangedLines);

public sealed record DiffCoverageResult(IReadOnlyList<FileDiffCoverage> Files)
{
    public int Executable => Files.Sum(f => f.ExecutableChangedLines);

    public int Covered => Files.Sum(f => f.CoveredChangedLines);

    public double? Percent => Executable == 0 ? null : 100.0 * Covered / Executable;
}

/// <summary>
/// Coverage of new lines (ADR-0011, PoC-4): which changed executable lines of a diff are hit by tests. Executable =
/// the line is instrumented in the cobertura report; changed = added or modified in the diff.
/// </summary>
public static partial class DiffCoverage
{
    /// <summary>Parses <c>git diff -U0</c> output into added or modified line numbers of the new file version.</summary>
    public static Dictionary<string, SortedSet<int>> ParseUnifiedDiff(string diff)
    {
        var result = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);
        SortedSet<int>? current = null;

        // Lines of the current hunk's body still to come on each side: they are code, even when they look like a header.
        var (oldLeft, newLeft) = (0, 0);
        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (oldLeft > 0 || newLeft > 0)
            {
                // "\ No newline at end of file" belongs to the hunk but is not one of its lines.
                switch (line.Length > 0 ? line[0] : ' ')
                {
                    case '+': newLeft--; break;
                    case '-': oldLeft--; break;
                    case '\\': break;
                    default: oldLeft--; newLeft--; break;
                }

                continue;
            }

            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var path = Unquote(line[4..].TrimEnd('\t'));
                current = path == "/dev/null" ? null : result[Normalize(path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path)] = [];
                continue;
            }

            var hunk = HunkHeader().Match(line);
            if (hunk.Success)
            {
                var start = int.Parse(hunk.Groups["start"].Value, CultureInfo.InvariantCulture);
                var count = hunk.Groups["count"].Success ? int.Parse(hunk.Groups["count"].Value, CultureInfo.InvariantCulture) : 1;
                var old = hunk.Groups["oldcount"].Success ? int.Parse(hunk.Groups["oldcount"].Value, CultureInfo.InvariantCulture) : 1;
                (oldLeft, newLeft) = (old, count);
                for (var k = 0; current is not null && k < count; k++)
                {
                    current.Add(start + k);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Line hits per file, relative to the repository root. The same line can appear in several methods: the most
    /// hits win. Several reports (one per test project) merge the same way.
    /// </summary>
    public static Dictionary<string, Dictionary<int, int>> ParseCobertura(Stream xml, string repoRoot, Dictionary<string, Dictionary<int, int>>? into = null)
    {
        var root = RootPrefix(repoRoot);
        var result = into ?? new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<string>();
        Dictionary<int, int>? current = null;
        using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                reader.Read();
                continue;
            }

            if (reader.Name == "source")
            {
                // Reading the content moves to the next node already.
                sources.Add(Normalize(reader.ReadElementContentAsString().Trim()));
                continue;
            }

            if (reader.Name == "class")
            {
                var file = Normalize(reader.GetAttribute("filename") ?? string.Empty);

                // Relative names are relative to one of the report's sources: the one that has the file.
                if (!IsAbsolute(file))
                {
                    var name = file;
                    var source = sources.FirstOrDefault(s => File.Exists(Path.Combine(s, name)))
                        ?? sources.FirstOrDefault(s => s.StartsWith(root, StringComparison.OrdinalIgnoreCase));
                    if (source is not null)
                    {
                        file = source.TrimEnd('/') + "/" + file;
                    }
                }

                if (file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    file = file[root.Length..];
                }

                if (!result.TryGetValue(file, out current))
                {
                    current = result[file] = [];
                }
            }
            else if (reader.Name == "line" && current is not null
                     && int.TryParse(reader.GetAttribute("number"), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                     && int.TryParse(reader.GetAttribute("hits"), NumberStyles.None, CultureInfo.InvariantCulture, out var hits))
            {
                current[number] = Math.Max(current.GetValueOrDefault(number), hits);
            }

            reader.Read();
        }

        return result;
    }

    public static DiffCoverageResult Compute(
        Dictionary<string, SortedSet<int>> changed,
        Dictionary<string, Dictionary<int, int>> coverage,
        Func<string, bool> include)
    {
        var files = new List<FileDiffCoverage>();
        foreach (var (path, lines) in changed.Where(c => include(c.Key)).OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            coverage.TryGetValue(path, out var hits);
            var executable = hits is null ? 0 : lines.Count(hits.ContainsKey);
            var covered = hits is null ? 0 : lines.Count(l => hits.TryGetValue(l, out var h) && h > 0);
            files.Add(new FileDiffCoverage(path, lines.Count, executable, covered));
        }

        return new DiffCoverageResult(files);
    }

    /// <summary>
    /// A path as git prints it in a diff header: <c>"b/src/Caf\303\251.cs"</c> with C escapes and octal UTF-8 bytes
    /// when it has unusual characters; a name with spaces may end with a tab, which the caller trims.
    /// </summary>
    internal static string Unquote(string path)
    {
        if (path.Length < 2 || path[0] != '"' || path[^1] != '"')
        {
            return path;
        }

        var bytes = new List<byte>();
        for (var i = 1; i < path.Length - 1; i++)
        {
            var c = path[i];
            if (c != '\\' || i + 1 >= path.Length - 1)
            {
                bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(c.ToString()));
                continue;
            }

            var next = path[++i];
            if (next is >= '0' and <= '7' && i + 2 < path.Length - 1)
            {
                bytes.Add(Convert.ToByte(path.Substring(i, 3), 8));
                i += 2;
                continue;
            }

            bytes.Add((byte)(next switch
            {
                'n' => '\n',
                't' => '\t',
                'r' => '\r',
                'a' => '\a',
                'b' => '\b',
                'f' => '\f',
                'v' => '\v',
                _ => next,
            }));
        }

        return System.Text.Encoding.UTF8.GetString([.. bytes]);
    }

    /// <summary>The repository root as a prefix of normalized absolute paths, without touching the file system.</summary>
    internal static string RootPrefix(string repoRoot)
    {
        var root = Normalize(repoRoot);
        return (IsAbsolute(root) ? root : Normalize(Path.GetFullPath(repoRoot))).TrimEnd('/') + "/";
    }

    internal static string Normalize(string path) => path.Replace('\\', '/');

    private static bool IsAbsolute(string path) => path.StartsWith('/') || (path.Length > 2 && path[1] == ':' && path[2] == '/');

    [GeneratedRegex(@"^@@ -\d+(?:,(?<oldcount>\d+))? \+(?<start>\d+)(?:,(?<count>\d+))? @@")]
    private static partial Regex HunkHeader();
}

using System.Text;
using System.Text.Json.Nodes;

namespace Factory.Domain.Profiles;

/// <summary>
/// What importing a profile would change: the changed field paths and a unified diff of the two
/// <c>factory.yaml</c> exports, which the UI shows next to the import button (ADR-0009).
/// </summary>
public sealed record ProfileDiff(IReadOnlyList<string> ChangedPaths, string Text)
{
    private const int Context = 3;

    public bool IsEmpty => ChangedPaths.Count == 0;

    public static ProfileDiff Compare(JsonObject before, JsonObject after)
    {
        var paths = new List<string>();
        CollectChanges(before, after, "", paths);
        var text = paths.Count == 0
            ? ""
            : Unified(ProfileYaml.Write(before).Split('\n'), ProfileYaml.Write(after).Split('\n'));
        return new ProfileDiff(paths, text);
    }

    private static void CollectChanges(JsonNode? before, JsonNode? after, string path, List<string> paths)
    {
        if (JsonNode.DeepEquals(before, after))
        {
            return;
        }

        if (before is JsonObject a && after is JsonObject b)
        {
            foreach (var key in a.Select(p => p.Key).Union(b.Select(p => p.Key)))
            {
                CollectChanges(a[key], b[key], ProfilePath.Property(path, key), paths);
            }
        }
        else if (before is JsonArray x && after is JsonArray y && x.Count == y.Count)
        {
            for (var i = 0; i < x.Count; i++)
            {
                CollectChanges(x[i], y[i], ProfilePath.Index(path, i), paths);
            }
        }
        else
        {
            paths.Add(path);
        }
    }

    /// <summary>A unified diff by longest common subsequence; profiles are a few hundred lines at most.</summary>
    internal static string Unified(string[] before, string[] after, string from = "current", string to = "repository")
    {
        var lcs = new int[before.Length + 1, after.Length + 1];
        for (var i = before.Length - 1; i >= 0; i--)
        {
            for (var j = after.Length - 1; j >= 0; j--)
            {
                lcs[i, j] = before[i] == after[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        // Edit script: (' ' | '-' | '+', line, old index, new index).
        var edits = new List<(char Op, string Line, int Old, int New)>();
        int p = 0, q = 0;
        while (p < before.Length || q < after.Length)
        {
            if (p < before.Length && q < after.Length && before[p] == after[q])
            {
                edits.Add((' ', before[p], p++, q++));
            }
            else if (p < before.Length && (q == after.Length || lcs[p + 1, q] >= lcs[p, q + 1]))
            {
                // Removed lines come before the added ones, as in git.
                edits.Add(('-', before[p], p++, q));
            }
            else
            {
                edits.Add(('+', after[q], p, q++));
            }
        }

        var text = new StringBuilder($"--- {from}\n+++ {to}\n");
        var index = 0;
        while (index < edits.Count)
        {
            var change = edits.FindIndex(index, e => e.Op != ' ');
            if (change < 0)
            {
                break;
            }

            var start = Math.Max(index, change - Context);
            var end = change;
            // Extend the hunk while the next change is within two contexts.
            while (true)
            {
                while (end < edits.Count && edits[end].Op != ' ')
                {
                    end++;
                }

                var next = edits.FindIndex(end, e => e.Op != ' ');
                if (next < 0 || next - end > 2 * Context)
                {
                    break;
                }

                end = next;
            }

            end = Math.Min(edits.Count, end + Context);

            var hunk = edits.GetRange(start, end - start);
            var oldCount = hunk.Count(e => e.Op != '+');
            var newCount = hunk.Count(e => e.Op != '-');
            text.Append("@@ -").Append(hunk[0].Old + 1).Append(',').Append(oldCount)
                .Append(" +").Append(hunk[0].New + 1).Append(',').Append(newCount).Append(" @@\n");
            foreach (var edit in hunk)
            {
                text.Append(edit.Op).Append(edit.Line).Append('\n');
            }

            index = end;
        }

        return text.ToString();
    }
}

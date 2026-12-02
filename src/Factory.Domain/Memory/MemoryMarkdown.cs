using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Domain.Memory;

/// <summary>
/// <c>memory.md</c> (ADR-0018): the export of a project's active facts grouped by area, and the import of
/// <c>.factory/memory.md</c> when a repository is connected. One fact is one list item:
/// <c>- **type** text _(scope, scope)_</c>, optionally followed by an indented <c>based on: ref; ref</c> line.
/// </summary>
public static partial class MemoryMarkdown
{
    public const string FileName = "memory.md";

    private static readonly Dictionary<FactType, string> TypeNames = new()
    {
        [FactType.Convention] = "convention",
        [FactType.Command] = "command",
        [FactType.Pitfall] = "pitfall",
        [FactType.FlakyTest] = "flaky_test",
        [FactType.Decision] = "decision",
        [FactType.Overview] = "overview",
    };

    public static string TypeName(FactType type) => TypeNames[type];

    public static FactType? ParseType(string name) =>
        TypeNames.FirstOrDefault(p => string.Equals(p.Value, name.Trim(), StringComparison.OrdinalIgnoreCase)) is { Value: not null } pair ? pair.Key : null;

    public static string Write(string projectName, IEnumerable<MemoryFact> facts)
    {
        var text = new StringBuilder().Append(CultureInfo.InvariantCulture, $"# Memory · {projectName}\n");
        foreach (var area in facts.GroupBy(f => f.Area).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture, $"\n## {area.Key}\n\n");
            foreach (var fact in area.OrderBy(f => f.Id))
            {
                text.Append(CultureInfo.InvariantCulture, $"- **{TypeName(fact.Type)}** {OneLine(fact.Text)}");
                if (fact.Scope.Count > 0)
                {
                    text.Append(CultureInfo.InvariantCulture, $" _({string.Join(", ", fact.Scope)})_");
                }

                text.Append(CultureInfo.InvariantCulture, $" <!-- {FactIds.Format(fact.Id)} -->\n");
                var refs = fact.Evidence.Where(e => e.Kind != EvidenceKind.Human).Select(e => OneLine(e.Ref)).ToList();
                if (refs.Count > 0)
                {
                    text.Append(CultureInfo.InvariantCulture, $"  based on: {string.Join("; ", refs)}\n");
                }
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// The facts of a <c>memory.md</c>: items under a <c>##</c> area heading; anything else is skipped. A <c>based on</c>
    /// reference is a doc or, with a line number, code; the file itself is the evidence of a fact without one.
    /// </summary>
    public static IReadOnlyList<FactInput> Read(string markdown)
    {
        var facts = new List<FactInput>();
        string? area = null;
        foreach (var raw in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.StartsWith("## ", StringComparison.Ordinal))
            {
                area = raw[3..].Trim();
                continue;
            }

            if (area is not null && Item().Match(raw) is { Success: true } item && ParseType(item.Groups["type"].Value) is { } type)
            {
                var text = Comment().Replace(item.Groups["text"].Value, "").Trim();
                var scope = Array.Empty<string>();
                if (ScopeSuffix().Match(text) is { Success: true } suffix)
                {
                    scope = suffix.Groups["scope"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    text = text[..suffix.Index].TrimEnd();
                }

                if (text.Length > 0)
                {
                    facts.Add(new FactInput(type, area, FactRules.Cut(text, FactRules.MaxText), scope, []));
                }

                continue;
            }

            if (facts.Count > 0 && BasedOn().Match(raw) is { Success: true } based)
            {
                var evidence = based.Groups["refs"].Value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(r => new Evidence(CodeRef().IsMatch(r) ? EvidenceKind.Code : EvidenceKind.Doc, r))
                    .ToList();
                facts[^1] = facts[^1] with { Evidence = FactRules.Merge(facts[^1].Evidence ?? [], evidence) };
            }
        }

        return facts;
    }

    private static string OneLine(string text) => text.ReplaceLineEndings(" ");

    [GeneratedRegex(@"^\s*[-*]\s+\*\*(?<type>[a-z_]+)\*\*\s+(?<text>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Item();

    [GeneratedRegex(@"<!--.*?-->")]
    private static partial Regex Comment();

    [GeneratedRegex(@"\s_\((?<scope>[^)]*)\)_$")]
    private static partial Regex ScopeSuffix();

    [GeneratedRegex(@"^\s+based on:\s*(?<refs>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex BasedOn();

    [GeneratedRegex(@":\d+$")]
    private static partial Regex CodeRef();
}

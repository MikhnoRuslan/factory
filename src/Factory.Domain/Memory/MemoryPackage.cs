using System.Globalization;
using System.Text;
using Factory.Domain.Pipeline;

namespace Factory.Domain.Memory;

/// <summary>A file of <c>.factory-run/memory/</c>, by its path inside that folder.</summary>
public sealed record MemoryFile(string Name, string Content);

/// <summary>What a step gets from project memory and which facts that is, for its receipt.</summary>
public sealed record MemoryPackage(IReadOnlyList<MemoryFile> Files, IReadOnlyList<MemoryFact> Given)
{
    public static readonly MemoryPackage Empty = new([], []);
}

/// <summary>
/// Project memory for one step (ADR-0018): <c>index.md</c> with a line per fact grouped by area, <c>relevant.md</c> with
/// the full text of the facts about the files the task touches (and of unscoped facts of the kinds the step needs),
/// <c>facts/&lt;id&gt;.md</c> for the rest of the index. Index and relevant facts together stay within the budget: over
/// it the index keeps only the areas of the relevant facts, then the facts cited most often. The critic gets only
/// conventions and pitfalls, never decisions, so its review stays its own; the judge gets the same facts as the critic
/// (T-038), among them what humans' STOP decisions taught about the reviewer's remarks.
/// </summary>
public static class MemoryPackages
{
    /// <summary>Characters per token, roughly, for the budget.</summary>
    public const int CharsPerToken = 4;

    private const int IndexLine = 160;

    public static MemoryPackage Build(IReadOnlyList<MemoryFact> facts, StepKind step, IReadOnlyCollection<string> paths, int budgetTokens)
    {
        var eligible = facts
            .Where(f => f.Status == FactStatus.Active && (!Reviews(step) || f.Type is FactType.Convention or FactType.Pitfall))
            .OrderByDescending(Usefulness).ThenByDescending(f => f.Cited).ThenBy(f => f.Id)
            .ToList();
        if (eligible.Count == 0)
        {
            return MemoryPackage.Empty;
        }

        // Every character of index.md and relevant.md counts: headers, each fact's index line and area heading too.
        var budget = (long)Math.Max(0, budgetTokens) * CharsPerToken;
        var unscoped = UnscopedTypes(step);
        var relevant = new List<MemoryFact>();
        var areasShown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long used = IndexHeader.Length + RelevantHeader.Length;
        long Cost(MemoryFact fact) => Line(fact).Length + 1 + (areasShown.Contains(fact.Area) ? 0 : fact.Area.Length + 5);
        foreach (var fact in eligible.Where(f => f.Scope.Count > 0 ? ScopeGlob.Overlaps(f.Scope, paths) : unscoped.Contains(f.Type)))
        {
            var size = Block(fact).Length + Cost(fact);
            if (used + size <= budget)
            {
                relevant.Add(fact);
                areasShown.Add(fact.Area);
                used += size;
            }
        }

        // The index: everything when it fits, otherwise the areas of the relevant facts, then the most useful lines.
        var relevantIds = relevant.Select(f => f.Id).ToHashSet();
        var indexed = eligible.Where(f => !relevantIds.Contains(f.Id)).ToList();
        if (used + indexed.Sum(f => Line(f).Length + 1) > budget)
        {
            // Without relevant facts there are no areas of the task: the most useful lines are kept instead.
            var areas = relevant.Select(f => f.Area).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (areas.Count > 0)
            {
                indexed = [.. indexed.Where(f => areas.Contains(f.Area))];
            }
        }

        var kept = new List<MemoryFact>();
        foreach (var fact in indexed)
        {
            var size = Cost(fact);
            if (used + size <= budget)
            {
                kept.Add(fact);
                areasShown.Add(fact.Area);
                used += size;
            }
        }

        if (relevant.Count == 0 && kept.Count == 0)
        {
            return MemoryPackage.Empty;
        }

        var files = new List<MemoryFile> { new("index.md", Index([.. relevant, .. kept])) };
        if (relevant.Count > 0)
        {
            files.Add(new("relevant.md", RelevantHeader + string.Concat(relevant.Select(Block))));
        }

        files.AddRange(kept.Select(f => new MemoryFile($"facts/{FactIds.Format(f.Id)}.md", Block(f))));
        return new MemoryPackage(files, [.. relevant, .. kept]);
    }

    /// <summary>The steps that review the change: they get conventions and pitfalls only.</summary>
    public static bool Reviews(StepKind step) => step is StepKind.Critic or StepKind.Judge;

    /// <summary>The share of steps that cited the fact when given it, smoothed so a new fact is not last.</summary>
    public static double Usefulness(MemoryFact fact) => (fact.Cited + 1.0) / (fact.Given + 2.0);

    /// <summary>Unscoped facts that go to <c>relevant.md</c>: what the step's kind of work needs about the whole project.</summary>
    public static IReadOnlySet<FactType> UnscopedTypes(StepKind step) => step switch
    {
        StepKind.Refinement or StepKind.Planning => new HashSet<FactType> { FactType.Convention, FactType.Decision, FactType.Overview, FactType.Pitfall },
        StepKind.Implement or StepKind.WriteTests => new HashSet<FactType> { FactType.Convention, FactType.Command, FactType.Pitfall, FactType.FlakyTest },
        _ => new HashSet<FactType> { FactType.Convention, FactType.Pitfall },
    };

    private const string IndexHeader = "# Project memory: index\n\nOne line per fact, by area. The full text: `relevant.md`, or `facts/<id>.md`.\n";
    private const string RelevantHeader = "# Project memory: facts for this step\n\n";

    private static string Index(IReadOnlyList<MemoryFact> facts)
    {
        var text = new StringBuilder(IndexHeader);
        foreach (var area in facts.GroupBy(f => f.Area, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            text.Append(CultureInfo.InvariantCulture, $"\n## {area.First().Area}\n\n");
            foreach (var fact in area.OrderBy(f => f.Id))
            {
                text.Append(Line(fact)).Append('\n');
            }
        }

        return text.ToString();
    }

    private static string Line(MemoryFact fact)
    {
        var text = fact.Text.ReplaceLineEndings(" ");
        if (text.Length > IndexLine)
        {
            text = text[..(IndexLine - 1)] + "…";
        }

        return $"- {FactIds.Format(fact.Id)} ({MemoryMarkdown.TypeName(fact.Type)}) {text}";
    }

    private static string Block(MemoryFact fact)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"## {FactIds.Format(fact.Id)} · {MemoryMarkdown.TypeName(fact.Type)} · {fact.Area}\n\n")
            .Append(fact.Text.Trim()).Append('\n');
        if (fact.Scope.Count > 0)
        {
            text.Append("\nAbout: ").Append(string.Join(", ", fact.Scope.Select(s => $"`{s}`"))).Append('\n');
        }

        var refs = fact.Evidence.Where(e => e.Kind is not EvidenceKind.Human).Select(e => e.Ref).Distinct(StringComparer.Ordinal).ToList();
        if (refs.Count > 0)
        {
            text.Append("Based on: ").Append(string.Join(", ", refs)).Append('\n');
        }

        return text.Append('\n').ToString();
    }
}

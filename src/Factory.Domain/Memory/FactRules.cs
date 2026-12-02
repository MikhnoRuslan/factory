using System.Text.RegularExpressions;

namespace Factory.Domain.Memory;

/// <summary>A field error in a fact a human sent, in the codes the UI renders (<c>validateMemoryFact</c>).</summary>
public sealed record FactError(string Path, string Code, int? Max = null);

/// <summary>
/// The text rules of project memory (ADR-0018): limits, cleaning, how two facts are compared, and how evidence merges.
/// </summary>
public static partial class FactRules
{
    /// <summary>Longest fact text, in characters.</summary>
    public const int MaxText = 600;

    public const int MaxArea = 80;
    public const int MaxScope = 20;
    public const int MaxEvidence = 10;
    public const int MaxQuote = 500;

    public static IReadOnlyList<FactError> Validate(FactInput input)
    {
        var errors = new List<FactError>();
        var text = input.Text.Trim();
        if (text.Length == 0)
        {
            errors.Add(new("text", "fact_text_required"));
        }
        else if (text.Length > MaxText)
        {
            errors.Add(new("text", "fact_text_too_long", MaxText));
        }

        var area = input.Area.Trim();
        if (area.Length == 0)
        {
            errors.Add(new("area", "fact_area_required"));
        }
        else if (area.Length > MaxArea)
        {
            errors.Add(new("area", "fact_area_too_long", MaxArea));
        }

        if (Clean(input.Scope).Count > MaxScope)
        {
            errors.Add(new("scope", "fact_scope_too_long", MaxScope));
        }

        return errors;
    }

    /// <summary>Trimmed area and text, scope without blanks and duplicates.</summary>
    public static FactInput Clean(FactInput input) =>
        input with { Area = input.Area.Trim(), Text = input.Text.Trim(), Scope = Clean(input.Scope), Evidence = input.Evidence is null ? null : Clean(input.Evidence) };

    public static IReadOnlyList<string> Clean(IReadOnlyList<string> scope) =>
        [.. scope.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)];

    /// <summary>Evidence with trimmed references and quotes; references left empty are dropped.</summary>
    public static IReadOnlyList<Evidence> Clean(IReadOnlyList<Evidence> evidence) =>
        [.. evidence
            .Select(e => e with { Ref = e.Ref.Trim(), Quote = string.IsNullOrWhiteSpace(e.Quote) ? null : Cut(e.Quote.Trim(), MaxQuote) })
            .Where(e => e.Ref.Length > 0)
            .DistinctBy(Key)
            .Take(MaxEvidence)];

    /// <summary>Adds evidence to a fact's, skipping references it already has.</summary>
    public static IReadOnlyList<Evidence> Merge(IReadOnlyList<Evidence> current, IEnumerable<Evidence> extra) =>
        [.. current, .. extra.Where(e => !current.Any(c => Key(c) == Key(e)))];

    /// <summary>Text compared loosely: case, backticks, periods and whitespace do not make two facts different.</summary>
    public static string Normalize(string text) => Loose().Replace(text.ToLowerInvariant(), " ").Trim();

    public static bool SameScope(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        a.Order(StringComparer.Ordinal).SequenceEqual(b.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>
    /// A duplicate is the same statement about the same paths: a fact with the same text about other paths is a
    /// different fact.
    /// </summary>
    public static bool IsDuplicate(MemoryFact fact, string text, IReadOnlyList<string> scope) =>
        Normalize(fact.Text) == Normalize(text) && SameScope(fact.Scope, scope);

    /// <summary>Cuts text to the limit with an ellipsis, so every stored fact can be edited and saved as it is.</summary>
    public static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    private static string Key(Evidence e) => $"{e.Kind}:{e.Ref}";

    [GeneratedRegex(@"[`.\s]+")]
    private static partial Regex Loose();
}

using System.Text.RegularExpressions;

namespace Factory.AgentRunner.Steps;

/// <summary>
/// Picks a few of the project's existing tests near the changed code for Write tests (ADR-0014): the step follows
/// their framework, naming, fixtures and assertions instead of guessing them.
/// </summary>
public static partial class TestExamples
{
    private const int MaxLines = 200;

    /// <summary>
    /// Up to <paramref name="count"/> tracked test files, closest to the changed source files first: a test named
    /// after a changed file, then the same language, then the longest common folder. Tests the change itself added
    /// or edited are left out: they are not the project's style yet.
    /// </summary>
    public static IReadOnlyList<string> Pick(IReadOnlyList<string> tracked, IReadOnlyList<string> changed, int count = 3)
    {
        var changedSet = changed.ToHashSet(StringComparer.Ordinal);
        var sources = changed.Where(f => !IsTest(f) && Code().IsMatch(f)).ToList();
        if (sources.Count == 0)
        {
            return [];
        }

        return tracked
            .Where(f => IsTest(f) && !changedSet.Contains(f))
            .Select(f => (File: f, Score: sources.Max(s => Score(f, s))))
            .OrderByDescending(t => t.Score)
            .ThenBy(t => t.File, StringComparer.Ordinal)
            .Take(count)
            .Select(t => t.File)
            .ToList();
    }

    /// <summary>The start of a test file, enough to show its style without filling the context.</summary>
    public static string Excerpt(string content)
    {
        var lines = content.ReplaceLineEndings("\n").Split('\n');
        return lines.Length <= MaxLines
            ? content
            : string.Join('\n', lines.Take(MaxLines)) + $"\n// ... {lines.Length - MaxLines} more lines\n";
    }

    public static bool IsTest(string path)
    {
        var name = Path.GetFileName(path);
        return Code().IsMatch(name)
            && (TestName().IsMatch(name) || path.Split('/').SkipLast(1).Any(d => TestFolder().IsMatch(d)));
    }

    private static int Score(string test, string source)
    {
        var stem = Stem(source);
        var named = stem.Length > 2 && Stem(test).Contains(stem, StringComparison.OrdinalIgnoreCase) ? 1000 : 0;
        var language = string.Equals(Path.GetExtension(test), Path.GetExtension(source), StringComparison.OrdinalIgnoreCase) ? 100 : 0;
        var folders = test.Split('/').SkipLast(1).Zip(source.Split('/').SkipLast(1)).TakeWhile(p => p.First == p.Second).Count();
        return named + language + folders;
    }

    private static string Stem(string path)
    {
        var name = Path.GetFileName(path);
        return name.Split('.')[0];
    }

    [GeneratedRegex(@"\.(cs|fs|vb|ts|tsx|js|jsx|mjs|py|java|kt|go|rb|php|rs|swift|scala|cpp|c)$", RegexOptions.IgnoreCase)]
    private static partial Regex Code();

    // Case matters: "IT" is an integration test suffix (OrdersIT.java), "Credit.cs" and "Audit.cs" are not tests.
    [GeneratedRegex(@"(Tests?|Spec|IT)\.[^.]+$|[._-]([Tt]est|[Ss]pec)\.[^.]+$|^test_.*\.py$|_test\.(go|py|rb|rs)$")]
    private static partial Regex TestName();

    [GeneratedRegex(@"^(tests?|specs?|__tests__|.*\.Tests)$", RegexOptions.IgnoreCase)]
    private static partial Regex TestFolder();
}

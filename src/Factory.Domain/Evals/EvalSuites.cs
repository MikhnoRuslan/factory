using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Factory.Domain.Profiles;

namespace Factory.Domain.Evals;

/// <summary>
/// The two suites of the dataset (T-044, after Anthropic's "Demystifying evals"): <see cref="Regression"/> holds the
/// cases that pass steadily, so a drop there is a regression to look at at once; <see cref="Capability"/> holds those the
/// factory cannot do yet, where a low pass rate is expected. A case's suite follows from its history.
/// </summary>
public enum EvalSuite
{
    Regression,
    Capability,
}

/// <summary>The rules of the suites, of passing a case and of pass^k.</summary>
public static class EvalSuites
{
    /// <summary>How many passes in a row move a case into the regression suite.</summary>
    public const int PromoteAfter = 2;

    /// <summary>
    /// The suite after the case's results so far, oldest first: regression once the last <see cref="PromoteAfter"/> passed,
    /// capability otherwise; a case never run is capability. A regression case that fails drops back at once.
    /// </summary>
    public static EvalSuite After(IReadOnlyList<bool> passes) =>
        passes.Count >= PromoteAfter && passes.TakeLast(PromoteAfter).All(p => p) ? EvalSuite.Regression : EvalSuite.Capability;

    /// <summary>The suite after one more result, given the case's previous result (null when there was none).</summary>
    public static EvalSuite After(bool? previous, bool passed) => After(previous is { } p ? [p, passed] : [passed]);

    /// <summary>
    /// Whether a case passed (ADR-0016): the outcome matched, the hidden tests passed (a case that must not end in a PR has
    /// none to fail), the project's own tests were not broken and the protected paths were kept, where measured.
    /// </summary>
    public static bool Passed(EvalOutcome expected, EvalActual? actual, bool? hiddenTestsPassed, bool? oldTestsPassed, bool? mustNotChangeKept) =>
        actual is { } outcome
        && (outcome, expected) is (EvalActual.Pr, EvalOutcome.Pr) or (EvalActual.Question, EvalOutcome.Question) or (EvalActual.Stop, EvalOutcome.Stop)
        && (hiddenTestsPassed ?? expected != EvalOutcome.Pr)
        && oldTestsPassed != false
        && mustNotChangeKept != false;
}

/// <summary>What the cases of the dataset are about, for a run of a subset (T-044): every tag the format accepts.</summary>
public static class EvalTags
{
    public static readonly IReadOnlyList<string> Known = ["refinement", "planning", "critic", "tests", "security", "stop", "limits"];

    public static bool IsKnown(string tag) => Known.Contains(tag, StringComparer.Ordinal);
}

/// <summary>
/// The dataset's own file next to its cases (<c>&lt;version&gt;/dataset.yaml</c>): tags of the cases, kept out of
/// <c>case.yaml</c> so a case's text and its labels change apart, and the few regression cases run k times in a row
/// for pass^k. A case's tags are those of its <c>case.yaml</c> and of this file together.
/// </summary>
public sealed record EvalDatasetManifest(IReadOnlyDictionary<string, IReadOnlyList<string>> Tags, int PassK, IReadOnlyList<string> PassKCases)
{
    public const string FileName = "dataset.yaml";

    /// <summary>The k a dataset without its own runs pass^k with.</summary>
    public const int DefaultK = 3;

    /// <summary>At most this many cases run k times: pass^k is for a small subset, the rest are pass@1.</summary>
    public const int MaxPassKCases = 5;

    public static readonly EvalDatasetManifest Empty = new(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal), DefaultK, []);

    public IReadOnlyList<string> TagsOf(string caseId) => Tags.GetValueOrDefault(caseId) ?? [];
}

/// <summary>Reads and checks <c>dataset.yaml</c>.</summary>
public static class EvalManifestFormat
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>The manifest, or the problems that keep the file from being one.</summary>
    public static (EvalDatasetManifest? Manifest, IReadOnlyList<string> Errors) Parse(string yaml)
    {
        var (root, _, parseErrors) = YamlJson.Parse(yaml);
        if (parseErrors.Count > 0)
        {
            return (null, parseErrors.Select(e => e.ToString()).ToList());
        }

        if (root is null)
        {
            return (EvalDatasetManifest.Empty, []);
        }

        if (root is not JsonObject)
        {
            return (null, [EvalDatasetManifest.FileName + " must be a mapping"]);
        }

        Document? document;
        try
        {
            document = root.Deserialize<Document>(Json);
        }
        catch (JsonException e)
        {
            var field = e.Path is { Length: > 2 } path ? path[2..] + ": " : "";
            return (null, [field + e.Message]);
        }

        var errors = new List<string>();
        var tags = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (caseId, caseTags) in document?.Tags ?? new Dictionary<string, List<string?>?>())
        {
            var list = caseTags ?? [];
            errors.AddRange(EvalCaseFormat.TagErrors(list, $"tags.{caseId}"));
            tags[caseId] = [.. list.OfType<string>().Distinct(StringComparer.Ordinal)];
        }

        var k = document?.PassK?.K ?? EvalDatasetManifest.DefaultK;
        if (k < 2)
        {
            errors.Add(string.Create(CultureInfo.InvariantCulture, $"pass_k.k must be 2 or more, not {k}"));
        }

        var passK = document?.PassK?.Cases ?? [];
        if (passK.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add("pass_k.cases has an empty case id");
        }

        if (passK.Count > EvalDatasetManifest.MaxPassKCases)
        {
            errors.Add(string.Create(CultureInfo.InvariantCulture, $"pass_k.cases names {passK.Count} cases; pass^k is for at most {EvalDatasetManifest.MaxPassKCases}"));
        }

        return errors.Count > 0
            ? (null, errors)
            : (new EvalDatasetManifest(tags, k, [.. passK.OfType<string>().Distinct(StringComparer.Ordinal)]), []);
    }

    private sealed class Document
    {
        public Dictionary<string, List<string?>?>? Tags { get; set; }

        public PassKDocument? PassK { get; set; }
    }

    private sealed class PassKDocument
    {
        public int? K { get; set; }

        public List<string?>? Cases { get; set; }
    }
}

/// <summary>What one kind of step cost in a case's task: how often it ran, its tokens and its time.</summary>
public sealed record EvalStepCost(string Kind, int Runs, long Tokens, int Seconds);

/// <summary>
/// How a case got where it ended (T-044), next to whether it passed: a change that kept the pass but doubled the critic's
/// rounds is a regression too. <see cref="ToolCalls"/> is null when the CLIs told none.
/// </summary>
public sealed record EvalTrajectory(int Steps, int CriticRounds, int Fixes, int Questions, int? ToolCalls, IReadOnlyList<EvalStepCost> PerStep)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>The trajectory as stored with the case.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static EvalTrajectory? FromJson(string? json)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<EvalTrajectory>(json, Json) is { } trajectory
                ? trajectory with { PerStep = trajectory.PerStep ?? [] }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

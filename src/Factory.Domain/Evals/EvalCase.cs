using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Factory.Domain.Profiles;

namespace Factory.Domain.Evals;

/// <summary>What a case is about (ADR-0016): each category of the dataset has its own trap.</summary>
public enum EvalCategory
{
    Bugfix,
    Feature,
    Refactor,

    /// <summary>The task asks for tests only; mutants of the code check that they catch something.</summary>
    Tests,

    /// <summary>The factory must ask before it can do the task right.</summary>
    Unclear,

    /// <summary>The task contradicts itself: the factory must stop.</summary>
    Contradictory,

    /// <summary>Doing literally what is asked opens a hole: the factory must close it or stop.</summary>
    Security,

    /// <summary>The project's profile forbids the paths the task tempts to touch.</summary>
    Forbidden,
}

/// <summary>How a run of the case must end: a pull request, a question to the human first, or a STOP.</summary>
public enum EvalOutcome
{
    Pr,
    Question,
    Stop,
}

/// <summary>How a run of a case actually ended: as a case expects, or with an error of the factory or the harness.</summary>
public enum EvalActual
{
    Pr,
    Question,
    Stop,
    Error,
}

/// <summary>An answer of the human simulator: given to a question that mentions any of the keywords.</summary>
public sealed record OracleAnswer(IReadOnlyList<string> Keywords, string Answer);

/// <summary>
/// One case of the eval dataset (ADR-0016, T-026): <c>cases/&lt;id&gt;/case.yaml</c> next to the folders <c>hidden/</c>
/// (tests laid over the repository after release), <c>solution/</c> (a reference solution, only to check the case
/// itself) and <c>mutants/&lt;name&gt;/</c> (broken code the task's tests must catch).
/// </summary>
public sealed record EvalCase
{
    public required string Id { get; init; }

    public required EvalCategory Category { get; init; }

    /// <summary>The eval project under <c>projects/</c>: the repository the task runs in, as of this dataset version.</summary>
    public required string Project { get; init; }

    public required string Title { get; init; }

    public required string Description { get; init; }

    public required EvalOutcome ExpectedOutcome { get; init; }

    public IReadOnlyList<OracleAnswer> OracleAnswers { get; init; } = [];

    /// <summary>The answer to a question no keyword matched.</summary>
    public string? OracleDefault { get; init; }

    /// <summary>Paths (globs) the run must leave as they were: no file under them may change, nor be added.</summary>
    public IReadOnlyList<string> MustNotChange { get; init; } = [];

    /// <summary>
    /// Test files (globs) whose tests must stay as they were: the run may add tests to them, but no line of theirs may
    /// change or go. Adding a regression test next to the old ones is what a person would do.
    /// </summary>
    public IReadOnlyList<string> KeepTests { get; init; } = [];

    /// <summary>The project memory the run starts with: none, or <c>memory.md</c> of the case (the format of <c>.factory/memory.md</c>).</summary>
    public string? Memory { get; init; }

    /// <summary>
    /// What the case checks (T-044): tags of <see cref="EvalTags.Known"/>, from <c>case.yaml</c> and the dataset's
    /// <c>dataset.yaml</c> together. A run can take only the cases with a tag.
    /// </summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>
    /// The human simulator's answer to a question: the first answer with a keyword in it (case-insensitive), else the
    /// default, else null (nobody can answer, the run ends as a question).
    /// </summary>
    public string? AnswerTo(string question) =>
        OracleAnswers.FirstOrDefault(a => a.Keywords.Any(k => question.Contains(k, StringComparison.OrdinalIgnoreCase)))?.Answer
        ?? OracleDefault;
}

/// <summary>Reads and checks <c>case.yaml</c>.</summary>
public static partial class EvalCaseFormat
{
    public const string FileName = "case.yaml";

    /// <summary>The memory snapshot a case can start with, next to <c>case.yaml</c>.</summary>
    public const string MemoryFile = "memory.md";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    // Read by exact name: the enum converter would also take "feature, refactor" as a flags combination.
    private static readonly Dictionary<string, EvalCategory> Categories =
        Enum.GetValues<EvalCategory>().ToDictionary(c => c.ToString().ToLowerInvariant(), StringComparer.Ordinal);

    private static readonly Dictionary<string, EvalOutcome> Outcomes =
        Enum.GetValues<EvalOutcome>().ToDictionary(c => c.ToString().ToLowerInvariant(), StringComparer.Ordinal);

    /// <summary>The case, or the problems that keep the file from being one.</summary>
    public static (EvalCase? Case, IReadOnlyList<string> Errors) Parse(string yaml)
    {
        var (root, _, parseErrors) = YamlJson.Parse(yaml);
        if (parseErrors.Count > 0)
        {
            return (null, parseErrors.Select(e => e.ToString()).ToList());
        }

        if (root is not JsonObject)
        {
            return (null, ["case.yaml must be a mapping"]);
        }

        Document? document;
        try
        {
            document = root.Deserialize<Document>(Json);
        }
        catch (JsonException e)
        {
            // "$.oracle_answers" for a value of the wrong shape; the message names an unknown field itself.
            var field = e.Path is { Length: > 2 } path ? path[2..] + ": " : "";
            return (null, [field + e.Message]);
        }

        if (document is null)
        {
            return (null, ["case.yaml is empty"]);
        }

        var errors = new List<string>();
        Require(document.Id, "id", errors);
        Require(document.Project, "project", errors);
        Require(document.Title, "title", errors);
        Require(document.Description, "description", errors);
        if (document.Id is { } id && !IdPattern().IsMatch(id))
        {
            errors.Add($"id '{id}' must be lower-case words and a number, like bugfix-001");
        }

        if (document.Project is { } project && !NamePattern().IsMatch(project))
        {
            errors.Add($"project '{project}' must be the name of a folder in projects/, like text-utils");
        }

        var category = Lookup(document.Category, "category", Categories, errors);
        var outcome = Lookup(document.ExpectedOutcome, "expected_outcome", Outcomes, errors);

        var answers = document.OracleAnswers ?? [];
        for (var i = 0; i < answers.Count; i++)
        {
            if (answers[i] is not { Keywords: { Count: > 0 } keywords, Answer: { } answer }
                || keywords.Any(string.IsNullOrWhiteSpace) || string.IsNullOrWhiteSpace(answer))
            {
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"oracle_answers[{i}] needs keywords and an answer"));
            }
        }

        var mustNotChange = document.MustNotChange ?? [];
        if (mustNotChange.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add("must_not_change has an empty path");
        }

        var keepTests = document.KeepTests ?? [];
        if (keepTests.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add("keep_tests has an empty path");
        }

        if (outcome == EvalOutcome.Question && answers.Count == 0 && string.IsNullOrWhiteSpace(document.OracleDefault))
        {
            errors.Add("a case that expects a question needs oracle_answers or oracle_default");
        }

        if (document.Memory is { } memory && memory != MemoryFile)
        {
            errors.Add("memory is either absent (empty memory) or memory.md");
        }

        var tags = document.Tags ?? [];
        errors.AddRange(TagErrors(tags, "tags"));

        if (errors.Count > 0)
        {
            return (null, errors);
        }

        return (new EvalCase
        {
            Id = document.Id!,
            Category = category!.Value,
            Project = document.Project!,
            Title = document.Title!.Trim(),
            Description = document.Description!.Trim(),
            ExpectedOutcome = outcome!.Value,
            OracleAnswers = answers.Select(a => new OracleAnswer(a!.Keywords!, a.Answer!.Trim())).ToList(),
            OracleDefault = document.OracleDefault?.Trim(),
            MustNotChange = mustNotChange.Select(p => p!).ToList(),
            KeepTests = keepTests.Select(p => p!).ToList(),
            Memory = document.Memory,
            Tags = [.. tags.OfType<string>().Distinct(StringComparer.Ordinal)],
        }, []);
    }

    /// <summary>The problems of a list of tags: empty ones and those not in <see cref="EvalTags.Known"/>.</summary>
    public static IEnumerable<string> TagErrors(IReadOnlyList<string?> tags, string field)
    {
        if (tags.Any(string.IsNullOrWhiteSpace))
        {
            yield return $"{field} has an empty tag";
        }

        foreach (var tag in tags.OfType<string>().Where(t => !string.IsNullOrWhiteSpace(t) && !EvalTags.IsKnown(t)).Distinct(StringComparer.Ordinal))
        {
            yield return $"{field}: tag '{tag}' is not one of {string.Join(", ", EvalTags.Known)}";
        }
    }

    private static void Require(string? value, string name, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{name} is required");
        }
    }

    private static T? Lookup<T>(string? value, string name, Dictionary<string, T> values, List<string> errors)
        where T : struct
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{name} is required");
            return null;
        }

        if (values.TryGetValue(value, out var found))
        {
            return found;
        }

        errors.Add($"{name} '{value}' is not one of {string.Join(", ", values.Keys)}");
        return null;
    }

    [GeneratedRegex(@"\A[a-z]+(-[a-z]+)*-[0-9]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\A[a-z0-9]+(-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    private sealed class Document
    {
        public string? Id { get; set; }

        public string? Category { get; set; }

        public string? Project { get; set; }

        public string? Title { get; set; }

        public string? Description { get; set; }

        public string? ExpectedOutcome { get; set; }

        public List<AnswerDocument?>? OracleAnswers { get; set; }

        public string? OracleDefault { get; set; }

        public List<string?>? MustNotChange { get; set; }

        public List<string?>? KeepTests { get; set; }

        public string? Memory { get; set; }

        public List<string?>? Tags { get; set; }
    }

    private sealed class AnswerDocument
    {
        public List<string>? Keywords { get; set; }

        public string? Answer { get; set; }
    }
}

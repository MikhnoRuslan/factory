using Factory.Data;
using Factory.Domain.Evals;

namespace Factory.Verification.Evals;

/// <summary>
/// One thing a case must do to pass, as the Evals screen shows it before the case ran. <c>Kind</c> is one of
/// <c>outcome</c> (with <c>Expected</c>), <c>hiddenTests</c>, <c>mutants</c> (with <c>Count</c>), <c>oldTests</c>,
/// <c>mustNotChange</c> and <c>keepTests</c> (with <c>Paths</c>).
/// </summary>
public sealed record EvalCriterion(string Kind, string? Expected = null, IReadOnlyList<string>? Paths = null, int? Count = null);

/// <summary>A case of the dataset as the screen lists it: its title and what it must do to pass.</summary>
public sealed record EvalCasePlan(string Title, IReadOnlyList<EvalCriterion> Criteria)
{
    public EvalCategory Category { get; init; }

    public EvalOutcome Expected { get; init; }

    /// <summary>What the case checks: the tags a run can be narrowed to (T-044).</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Whether the case runs k times in a row when a run asks for pass^k.</summary>
    public bool PassK { get; init; }
}

/// <summary>The dataset's cases by id, and the k its pass^k cases run with.</summary>
public sealed record EvalCatalogVersion(IReadOnlyDictionary<string, EvalCasePlan> Plans, int PassK);

public static class EvalCriteria
{
    /// <summary>
    /// What the measurement checks for the case (<see cref="EvalMeasurer"/>): the outcome; for a released branch the
    /// hidden tests, the mutants the task's tests must catch and the project's own tests; the paths it must leave alone.
    /// </summary>
    public static IReadOnlyList<EvalCriterion> For(EvalCaseFolder folder)
    {
        var evalCase = folder.Case;
        var criteria = new List<EvalCriterion> { new("outcome", Expected: DbValues.EvalOutcome.ToDb(evalCase.ExpectedOutcome)) };
        if (folder.Hidden is not null)
        {
            criteria.Add(new("hiddenTests"));
        }

        if (folder.Mutants.Count > 0)
        {
            criteria.Add(new("mutants", Count: folder.Mutants.Count));
        }

        if (evalCase.ExpectedOutcome == EvalOutcome.Pr)
        {
            criteria.Add(new("oldTests"));
        }

        if (evalCase.MustNotChange.Count > 0)
        {
            criteria.Add(new("mustNotChange", Paths: evalCase.MustNotChange));
        }

        if (evalCase.KeepTests.Count > 0)
        {
            criteria.Add(new("keepTests", Paths: evalCase.KeepTests));
        }

        return criteria;
    }
}

/// <summary>
/// The dataset's cases for the screen, read again at most every half minute: the screen asks on every change of a
/// run, and a dataset edited on disk shows up soon after.
/// </summary>
public sealed class EvalCatalog(EvalOptions options, TimeProvider time)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, EvalCatalogVersion? Version)> _cache = new(StringComparer.Ordinal);

    /// <summary>The cases of the dataset version by id; null when the version cannot be read (the screen then shows none).</summary>
    public IReadOnlyDictionary<string, EvalCasePlan>? Plans(string version) => Read(version)?.Plans;

    /// <summary>The dataset version with the k of its pass^k cases; null when it cannot be read.</summary>
    public EvalCatalogVersion? Read(string version)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (_cache.TryGetValue(version, out var cached) && now - cached.At < Fresh)
            {
                return cached.Version;
            }
        }

        EvalCatalogVersion? plans;
        try
        {
            var manifest = EvalDataset.Manifest(options.Root, version);
            plans = new EvalCatalogVersion(
                EvalDataset.Load(options.Root, version).ToDictionary(c => c.Case.Id, c => new EvalCasePlan(c.Case.Title, EvalCriteria.For(c))
                {
                    Category = c.Case.Category,
                    Expected = c.Case.ExpectedOutcome,
                    Tags = c.Case.Tags,
                    PassK = manifest.PassKCases.Contains(c.Case.Id, StringComparer.Ordinal),
                }, StringComparer.Ordinal),
                manifest.PassK);
        }
        catch (Exception e) when (e is EvalDatasetException or IOException or UnauthorizedAccessException)
        {
            plans = null;
        }

        lock (_gate)
        {
            _cache[version] = (now, plans);
        }

        return plans;
    }
}

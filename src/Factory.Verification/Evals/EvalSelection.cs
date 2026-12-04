using Factory.Data;
using Factory.Domain.Evals;

namespace Factory.Verification.Evals;

/// <summary>
/// What a person asks a run to take (T-044): one suite or both, the cases with any of the tags or all, and whether the
/// dataset's pass^k cases run k times in a row.
/// </summary>
public sealed record EvalRunRequest(EvalSuite? Suite = null, IReadOnlyList<string>? Tags = null, bool PassK = false)
{
    public static readonly EvalRunRequest All = new();
}

/// <summary>How a start ended: the run's id, or why there is none.</summary>
public sealed record EvalStartResult(long? RunId, bool NoCases = false)
{
    public static readonly EvalStartResult AnotherRunGoing = new(RunId: null);
}

public static class EvalSelection
{
    /// <summary>The suite of each case now, by its history (a case never run is capability).</summary>
    public static EvalSuite SuiteOf(string caseId, IReadOnlyDictionary<string, IReadOnlyList<EvalTrial>> history) =>
        history.TryGetValue(caseId, out var trials) && trials.Count > 0 ? trials[^1].SuiteAfter : EvalSuite.Capability;

    /// <summary>
    /// The cases the run takes, in dataset order: those of the suite asked for that have any of the tags asked for; with
    /// pass^k, the manifest's pass^k cases among them get k tries.
    /// </summary>
    public static IReadOnlyList<EvalPlannedCase> Choose(
        IEnumerable<EvalCase> cases, IReadOnlyDictionary<string, IReadOnlyList<EvalTrial>> history, EvalDatasetManifest manifest, EvalRunRequest request) =>
        [.. cases
            .Where(c => request.Suite is not { } suite || SuiteOf(c.Id, history) == suite)
            .Where(c => request.Tags is not { Count: > 0 } tags || c.Tags.Any(t => tags.Contains(t, StringComparer.Ordinal)))
            .Select(c => new EvalPlannedCase(c, request.PassK && manifest.PassKCases.Contains(c.Id, StringComparer.Ordinal) ? manifest.PassK : 1))];
}

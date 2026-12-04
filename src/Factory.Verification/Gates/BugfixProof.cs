using System.Globalization;
using System.Text.RegularExpressions;
using Factory.Domain.Profiles;

namespace Factory.Verification.Gates;

/// <summary>
/// The proof of a bug fix (T-043, ADR-0011): the change's new and changed test files run on the base commit, and at
/// least one test that passes with the change must fail there. Otherwise the tests do not show that the bug is fixed.
/// The run itself is <see cref="Baselines.ProveFixAsync"/>; this decides from the results. The gate blocks only when the
/// profile says so (<c>acceptance.bugfix_proof.blocking</c>); a run that could not happen never blocks.
/// </summary>
public static partial class BugfixProof
{
    /// <summary>The rule of the finding when no test fails on the base commit.</summary>
    public const string UnprovenRule = "unproven_fix";

    /// <summary>The rule of the finding when the tests could not run on the base commit.</summary>
    public const string InconclusiveRule = "proof_not_run";

    private static readonly GateKind[] TestKinds = [GateKind.Unit, GateKind.Integration, GateKind.Property];

    /// <summary>A file of tests: in a test folder or project, or named like one (<c>*.test.ts</c>, <c>test_*.py</c>, <c>*Tests.cs</c>).</summary>
    public static bool IsTestFile(string path) => AcceptanceGates.IsTestPath(path) || TestFileName().IsMatch(path.Split('/')[^1]);

    /// <param name="head">The test gates of the change.</param>
    /// <param name="onBase">The test gates on the base commit with the change's test files in it; null when they did not run.</param>
    /// <param name="testFiles">How many test files the change adds or changes.</param>
    /// <param name="notRun">Why the tests could not run on the base commit (it did not build with them, say).</param>
    public static GateResult Judge(
        IReadOnlyList<GateResult> head, IReadOnlyList<GateResult>? onBase, Baseline? baseline, int testFiles, string? notRun, bool blocking, TimeSpan duration)
    {
        if (testFiles == 0)
        {
            return Unproven("The change adds or changes no test files: nothing shows the bug is fixed.", blocking, duration);
        }

        if (notRun is not null || onBase is null)
        {
            return Inconclusive($"The new and changed tests could not run on the base commit: {notRun ?? "no results"}", duration);
        }

        var proving = new List<string>();
        var compared = false;
        var unread = new List<GateKind>();
        foreach (var before in onBase.Where(g => TestKinds.Contains(g.Kind)))
        {
            if (head.FirstOrDefault(g => g.Kind == before.Kind && g.Tests is not null) is not { } after)
            {
                continue;
            }

            // A gate that ran with the change but left no results on the base commit (its tests did not build there):
            // the new test may be in it, so passing elsewhere proves nothing either way.
            if (before.Tests is null)
            {
                unread.Add(before.Kind);
                continue;
            }

            compared = true;
            var passedAfter = after.Tests!.Except(after.Failed, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            var known = baseline?.For(before.Kind) ?? [];
            proving.AddRange(before.Failed.Where(t => passedAfter.Contains(t) && !known.Contains(t, StringComparer.Ordinal)));
        }

        if (!compared)
        {
            return Inconclusive("The test gates left no test results to compare on the base commit.", duration);
        }

        if (proving.Count == 0 && unread.Count > 0)
        {
            return Inconclusive(
                $"The {string.Join(", ", unread.Select(AcceptanceGates.Name))} tests left no results on the base commit (they may not build there).", duration);
        }

        if (proving.Count == 0)
        {
            return Unproven("Every new and changed test passes on the base commit too: none shows the bug is fixed.", blocking, duration);
        }

        var names = proving.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"{names.Count} tests fail before the change and pass after it: {string.Join(", ", names.Take(5))}{(names.Count > 5 ? ", …" : "")}");
        return new GateResult(GateKind.Regression, GateStatus.Passed, null, duration, summary, [], [], [], [], Tests: names);
    }

    private static GateResult Unproven(string reason, bool blocking, TimeSpan duration)
    {
        var finding = new SecurityFinding(UnprovenRule, blocking ? Severity.High : Severity.Medium,
            reason + (blocking ? "" : " (reported only: the profile does not block on it)"), Blocking: blocking);
        return new GateResult(GateKind.Regression, blocking ? GateStatus.Failed : GateStatus.Passed, null, duration, finding.Message,
            blocking ? [reason] : [], blocking ? [reason] : [], [], [], Findings: [finding], Tests: []);
    }

    private static GateResult Inconclusive(string reason, TimeSpan duration) =>
        new(GateKind.Regression, GateStatus.Skipped, null, duration, reason, [], [], [], [],
            Findings: [new SecurityFinding(InconclusiveRule, Severity.Low, reason)]);

    [GeneratedRegex(@"(\.(test|spec)\.[^.]+$)|(^test_.*\.py$)|(_test\.(py|go)$)|(Tests?\.(cs|fs|vb|java|kt)$)")]
    private static partial Regex TestFileName();
}

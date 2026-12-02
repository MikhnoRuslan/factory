using System.Text.RegularExpressions;

namespace Factory.Domain.Memory;

/// <summary>What lint found about one fact, for the code to flag it; with the version it judged (0: any).</summary>
public sealed record LintFlag(long FactId, StaleReason Reason, int Version = 0);

/// <summary>A pair of active facts the lint model found contradicting or saying the same.</summary>
public sealed record LintPair(LintPairKind Kind, long FactId, long OtherId, string Note);

public enum LintPairKind
{
    Contradiction,
    Duplicate,
}

/// <summary>
/// Lint by code (ADR-0018), without a model: a path of the fact's scope or evidence is gone from the default branch
/// (deleted or renamed); most files of its scope changed since a human last confirmed it; nobody used it for half a
/// year. A fact flagged here is <c>stale</c> and not given to agents until a human confirms or retires it.
/// </summary>
public static partial class MemoryLintRules
{
    public static readonly TimeSpan Unused = TimeSpan.FromDays(180);

    /// <summary>Files of a scope that changed since confirmation, at least, and at least this share of them.</summary>
    public const int MinChanged = 3;

    /// <summary>
    /// When lint counts a fact's files as changed since: the last confirmation by a human, otherwise its creation.
    /// </summary>
    public static DateTimeOffset Since(MemoryFact fact) => fact.ConfirmedAt ?? fact.CreatedAt;

    /// <param name="files">The files of the default branch now.</param>
    /// <param name="changed">The files changed on the default branch since <see cref="Since"/>, or null when unknown.</param>
    public static StaleReason? Check(MemoryFact fact, IReadOnlyCollection<string> files, IReadOnlyCollection<string>? changed, DateTimeOffset now)
    {
        foreach (var path in EvidencePaths(fact))
        {
            if (!files.Contains(path))
            {
                return new StaleReason("path_deleted", Path: path);
            }
        }

        var scoped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var glob in fact.Scope)
        {
            var matched = files.Where(f => ScopeGlob.Matches(glob, f)).ToList();
            if (matched.Count == 0)
            {
                return new StaleReason("path_deleted", Path: glob);
            }

            scoped.UnionWith(matched);

            // Files of the scope deleted since count as changed ones: what is left of a folder is not the folder.
            if (changed is not null)
            {
                scoped.UnionWith(changed.Where(c => !files.Contains(c) && ScopeGlob.Matches(glob, c)));
            }
        }

        if (changed is not null && scoped.Count > 0)
        {
            var touched = scoped.Count(changed.Contains);
            if (touched >= MinChanged && touched * 2 >= scoped.Count)
            {
                return new StaleReason("files_changed", Count: touched);
            }
        }

        var last = new[] { fact.ConfirmedAt ?? fact.CreatedAt, fact.LastGivenAt ?? DateTimeOffset.MinValue }.Max();
        return now - last >= Unused ? new StaleReason("unused", Days: (int)(now - last).TotalDays) : null;
    }

    /// <summary>The repository paths a fact's doc and code evidence name (a code line's path without its line).</summary>
    public static IEnumerable<string> EvidencePaths(MemoryFact fact) =>
        fact.Evidence
            .Where(e => e.Kind is EvidenceKind.Doc or EvidenceKind.Code)
            .Select(e => ScopeGlob.Normalize(e.Kind == EvidenceKind.Code ? LineSuffix().Replace(e.Ref.Trim(), "") : e.Ref))
            .Where(p => p.Length > 0 && !p.Contains("://", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal);

    /// <summary>
    /// The model's pairs as flags: a contradiction flags both facts, each pointing at the other; a near duplicate flags
    /// the newer one as a duplicate of the older. Pairs naming a fact that is not active are ignored.
    /// </summary>
    public static IReadOnlyList<LintFlag> Flags(IEnumerable<LintPair> pairs, IReadOnlySet<long> active)
    {
        var flags = new Dictionary<long, LintFlag>();
        foreach (var pair in pairs.Where(p => p.FactId != p.OtherId && active.Contains(p.FactId) && active.Contains(p.OtherId)))
        {
            if (pair.Kind == LintPairKind.Contradiction)
            {
                flags.TryAdd(pair.FactId, new LintFlag(pair.FactId, new StaleReason("conflicts_with", FactId: pair.OtherId, Note: pair.Note)));
                flags.TryAdd(pair.OtherId, new LintFlag(pair.OtherId, new StaleReason("conflicts_with", FactId: pair.FactId, Note: pair.Note)));
            }
            else
            {
                var (older, newer) = pair.FactId < pair.OtherId ? (pair.FactId, pair.OtherId) : (pair.OtherId, pair.FactId);
                flags.TryAdd(newer, new LintFlag(newer, new StaleReason("duplicate_of", FactId: older, Note: pair.Note)));
            }
        }

        return [.. flags.Values];
    }

    [GeneratedRegex(@":\d+(-\d+)?$")]
    private static partial Regex LineSuffix();
}

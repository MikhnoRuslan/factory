namespace Factory.Domain.Memory;

public enum CuratorVerdict
{
    New,
    DuplicateOf,
    Contradicts,
    Drop,
}

/// <summary>
/// The curator's answer for one candidate (ADR-0018): a new fact, a duplicate of an active fact, a contradiction of one
/// (with its note), or nothing worth keeping. Type, area, text and scope are the candidate rewritten as a statement.
/// </summary>
public sealed record CuratorDecision(
    CuratorVerdict Verdict,
    FactType? Type = null,
    string? Area = null,
    string? Text = null,
    IReadOnlyList<string>? Scope = null,
    long? FactId = null,
    string? Note = null);

/// <summary>What applying a candidate does to memory.</summary>
public abstract record ApplyOutcome
{
    private ApplyOutcome()
    {
    }

    /// <summary>Not kept: a guess without evidence, or what the curator dropped.</summary>
    public sealed record Drop(string Reason) : ApplyOutcome;

    /// <summary>Evidence goes to an active fact that says the same about the same paths.</summary>
    public sealed record Merge(long FactId) : ApplyOutcome;

    /// <summary>Waits for a human next to the active fact it contradicts.</summary>
    public sealed record Conflict(long FactId, string Note) : ApplyOutcome;

    /// <summary>Applied at once as an active fact.</summary>
    public sealed record Apply : ApplyOutcome;
}

/// <summary>
/// The rules of applying a candidate, the same for every source (ADR-0018): no verified evidence → dropped; contradicts
/// an active fact → conflict (a contradiction outranks a duplicate); the same statement about the same paths as an
/// active fact → merged; otherwise active at once. Only the project's active facts count.
/// </summary>
public static class MemoryRules
{
    public const string NoEvidence = "no_evidence";
    public const string CuratorDropped = "curator";

    public static ApplyOutcome Decide(
        int verifiedEvidence, CuratorDecision decision, string text, IReadOnlyList<string> scope, IReadOnlyCollection<MemoryFact> active)
    {
        if (verifiedEvidence == 0)
        {
            return new ApplyOutcome.Drop(NoEvidence);
        }

        MemoryFact? Active(long? id) => id is null ? null : active.FirstOrDefault(f => f.Id == id && f.Status == FactStatus.Active);

        switch (decision.Verdict)
        {
            case CuratorVerdict.Drop:
                return new ApplyOutcome.Drop(CuratorDropped);

            case CuratorVerdict.Contradicts when Active(decision.FactId) is { } target:
                return new ApplyOutcome.Conflict(target.Id, decision.Note?.Trim() ?? "");

            // A duplicate is about the same paths: the curator may see the same idea, but a fact about other paths is
            // a fact of its own.
            case CuratorVerdict.DuplicateOf when Active(decision.FactId) is { } same && FactRules.SameScope(same.Scope, scope):
                return new ApplyOutcome.Merge(same.Id);
        }

        return active.FirstOrDefault(f => f.Status == FactStatus.Active && FactRules.IsDuplicate(f, text, scope)) is { } duplicate
            ? new ApplyOutcome.Merge(duplicate.Id)
            : new ApplyOutcome.Apply();
    }

    /// <summary>Which statuses a human action applies to.</summary>
    public static bool Allows(MemoryReviewAction action, FactStatus status) => action switch
    {
        MemoryReviewAction.Accept or MemoryReviewAction.KeepExisting or MemoryReviewAction.KeepBoth => status == FactStatus.Conflict,
        MemoryReviewAction.Confirm => status == FactStatus.Stale,
        MemoryReviewAction.Retire => status is FactStatus.Active or FactStatus.Stale,
        MemoryReviewAction.Restore => status == FactStatus.Retired,
        _ => false,
    };
}

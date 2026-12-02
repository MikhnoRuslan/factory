using System.Globalization;
using Factory.Domain.Pipeline;

namespace Factory.Domain.Memory;

/// <summary>What kind of knowledge a fact is (ADR-0018).</summary>
public enum FactType
{
    Convention,
    Command,
    Pitfall,
    FlakyTest,
    Decision,
    Overview,
}

/// <summary>
/// A grounded fact without a conflict applies at once (<see cref="Active"/>); one that contradicts an active fact waits
/// for a human (<see cref="Conflict"/>); <see cref="Stale"/> was flagged by lint or by an agent; <see cref="Retired"/> left
/// memory. Only active facts are given to agents.
/// </summary>
public enum FactStatus
{
    Active,
    Conflict,
    Stale,
    Retired,
}

public enum EvidenceKind
{
    Doc,
    Code,
    Ticket,
    PrComment,
    Log,
    Human,
}

/// <summary>Where a fact came from.</summary>
public enum FactSourceKind
{
    HumanAnswer,
    HumanDecision,
    PrReview,
    Acceptance,
    Agent,
    Manual,
    Repo,
}

/// <summary>What happened to the fact a conflict is against while it waited for a human.</summary>
public enum ConflictChange
{
    TargetEdited,
    TargetReplaced,
    TargetRestored,
}

public enum MemoryEventKind
{
    Learned,
    Merged,
    Dropped,
    Conflict,
    Resolved,
    Imported,
    Edited,
    Confirmed,
    Retired,
    Restored,
    Flagged,
    Added,
    Lint,
    Exported,
}

public enum MemoryActor
{
    Human,
    Curator,
    Lint,
    Orchestrator,
}

/// <summary>
/// A human's decision on a fact: the first three resolve a conflict; the rest act on active, flagged and retired facts.
/// </summary>
public enum MemoryReviewAction
{
    Accept,
    KeepExisting,
    KeepBoth,
    Confirm,
    Retire,
    Restore,
}

/// <summary>Where a candidate for memory stands: waiting for the curator, or what became of it.</summary>
public enum CandidateStatus
{
    Pending,
    Applied,
    Merged,
    Conflict,
    Dropped,
}

/// <summary>What a fact rests on: a path (<c>README.md</c>, <c>src/x.cs:42</c>), a ticket or PR reference, a log name.</summary>
public sealed record Evidence(EvidenceKind Kind, string Ref, string? Quote = null);

/// <summary>Where a fact came from: the task (and step, or PR comment author) for everything but manual and repo facts.</summary>
public sealed record FactSource(FactSourceKind Kind, long? TaskId = null, StepKind? Step = null, string? Author = null);

/// <summary>A contradiction waiting for a human: the active fact it is against and how, as the curator put it.</summary>
public sealed record FactConflict(long FactId, string Note, ConflictChange? Change = null, long? From = null);

/// <summary>Why lint or an agent flagged an active fact; stored as JSON in the shape of the UI's <c>StaleReason</c>.</summary>
public sealed record StaleReason(string Code, string? Path = null, int? Count = null, long? TaskId = null, string? Note = null, long? FactId = null, int? Days = null)
{
    public static StaleReason Contradiction(long taskId, string note) => new("contradiction", TaskId: taskId, Note: note);
}

public sealed record MemoryFact
{
    public required long Id { get; init; }
    public required long ProjectId { get; init; }
    public required FactType Type { get; init; }
    public required string Area { get; init; }
    public required string Text { get; init; }
    public required IReadOnlyList<string> Scope { get; init; }
    public required IReadOnlyList<Evidence> Evidence { get; init; }
    public required FactSource Source { get; init; }
    public required FactStatus Status { get; init; }
    public long? Supersedes { get; init; }
    public FactConflict? Conflict { get; init; }
    public StaleReason? StaleReason { get; init; }
    public required int Version { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }
    public int Given { get; init; }
    public int Cited { get; init; }
    public DateTimeOffset? LastGivenAt { get; init; }
}

/// <summary>A fact as a human or an import writes it; evidence is optional for a human, who is the evidence.</summary>
public sealed record FactInput(FactType Type, string Area, string Text, IReadOnlyList<string> Scope, IReadOnlyList<Evidence>? Evidence = null);

/// <summary>Fact ids as the UI and agents see them: <c>M-12</c>.</summary>
public static class FactIds
{
    public static string Format(long id) => "M-" + id.ToString(CultureInfo.InvariantCulture);

    public static long? Parse(string? id) =>
        id is not null && id.StartsWith("M-", StringComparison.Ordinal)
        && long.TryParse(id.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : null;
}

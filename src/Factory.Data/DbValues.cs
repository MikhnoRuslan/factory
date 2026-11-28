using System.Collections.Frozen;
using Factory.Domain;

namespace Factory.Data;

/// <summary>
/// Two-way map between a domain enum and the text the schema stores. Spelled out per value so a C# rename cannot
/// silently change stored data; the values must match the CHECK constraints in the migrations.
/// </summary>
public sealed class DbValueMap<T>
    where T : struct, Enum
{
    private readonly FrozenDictionary<T, string> _toDb;
    private readonly FrozenDictionary<string, T> _fromDb;

    public DbValueMap(IReadOnlyDictionary<T, string> values)
    {
        var missing = Enum.GetValues<T>().Where(v => !values.ContainsKey(v)).ToList();
        if (missing.Count > 0)
        {
            throw new ArgumentException($"{typeof(T).Name}: no database value for {string.Join(", ", missing)}.", nameof(values));
        }

        _toDb = values.ToFrozenDictionary();
        _fromDb = values.ToFrozenDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);
    }

    public IEnumerable<string> DbValues => _toDb.Values;

    public string ToDb(T value) => _toDb[value];

    public T FromDb(string value) =>
        _fromDb.TryGetValue(value, out var result)
            ? result
            : throw new InvalidOperationException($"Unknown {typeof(T).Name} value '{value}' in the database.");
}

public static class DbValues
{
    public static readonly DbValueMap<Scm> Scm = new(new Dictionary<Scm, string>
    {
        [Domain.Scm.GitHub] = "github",
        [Domain.Scm.Bitbucket] = "bitbucket",
    });

    public static readonly DbValueMap<ProfileSource> ProfileSource = new(new Dictionary<ProfileSource, string>
    {
        [Domain.ProfileSource.Default] = "default",
        [Domain.ProfileSource.Repo] = "repo",
        [Domain.ProfileSource.Ui] = "ui",
    });

    public static readonly DbValueMap<TaskSource> TaskSource = new(new Dictionary<TaskSource, string>
    {
        [Domain.TaskSource.Manual] = "manual",
        [Domain.TaskSource.Jira] = "jira",
        [Domain.TaskSource.GitHub] = "github",
    });

    public static readonly DbValueMap<FactoryTaskStatus> TaskStatus = new(new Dictionary<FactoryTaskStatus, string>
    {
        [FactoryTaskStatus.Queued] = "queued",
        [FactoryTaskStatus.Running] = "running",
        [FactoryTaskStatus.WaitingHuman] = "waiting_human",
        [FactoryTaskStatus.Paused] = "paused",
        [FactoryTaskStatus.Done] = "done",
        [FactoryTaskStatus.Stopped] = "stopped",
        [FactoryTaskStatus.Cancelled] = "cancelled",
    });

    public static readonly DbValueMap<WaitingKind> WaitingKind = new(new Dictionary<WaitingKind, string>
    {
        [Domain.WaitingKind.Answers] = "answers",
        [Domain.WaitingKind.PlanApproval] = "plan_approval",
        [Domain.WaitingKind.Stop] = "stop",
        [Domain.WaitingKind.PrReview] = "pr_review",
    });

    public static readonly DbValueMap<TaskOutcome> TaskOutcome = new(new Dictionary<TaskOutcome, string>
    {
        [Domain.TaskOutcome.Merged] = "merged",
        [Domain.TaskOutcome.PrOpen] = "pr_open",
        [Domain.TaskOutcome.BranchReady] = "branch_ready",
        [Domain.TaskOutcome.Stopped] = "stopped",
        [Domain.TaskOutcome.Cancelled] = "cancelled",
    });

    public static readonly DbValueMap<EventActor> EventActor = new(new Dictionary<EventActor, string>
    {
        [Domain.EventActor.Orchestrator] = "orchestrator",
        [Domain.EventActor.Worker] = "worker",
        [Domain.EventActor.Human] = "human",
        [Domain.EventActor.System] = "system",
    });
}

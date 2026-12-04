using Factory.Domain.Profiles;

namespace Factory.Domain.Readiness;

/// <summary>How one item of a project's readiness check came out (T-035).</summary>
public enum ReadinessStatus
{
    Ok,

    /// <summary>Works, but not as one may expect: a gate that will be skipped, an image not pulled yet.</summary>
    Warning,

    /// <summary>Will not work: a task would fail or spend limits on a loop that cannot end.</summary>
    Failed,

    /// <summary>Turned off in the profile: not checked.</summary>
    Off,
}

/// <summary>The groups of the check list on the screen.</summary>
public enum ReadinessGroup
{
    Profile,
    Access,
    Agents,
    Build,
    Gates,
    Security,

    /// <summary>Mail when a task waits for a human (T-014).</summary>
    Notifications,
}

/// <summary>
/// A change of the profile that fixes an item: <see cref="Value"/> written at <see cref="Path"/> of the profile document
/// (the <c>factory.yaml</c> shape, e.g. <c>acceptance.tests.unit.command</c>) and saved as a new version.
/// </summary>
public sealed record ReadinessFix(string Path, string Value);

/// <summary>
/// One item of the check: what was checked (<see cref="Key"/>, e.g. <c>gate.unit</c>), how it came out, why as a code
/// with parameters the screen words (<see cref="Code"/>, e.g. <c>no_command</c>), the command output when there is one,
/// and a fix when the factory knows one.
/// </summary>
public sealed record ReadinessItem(
    ReadinessGroup Group,
    string Key,
    ReadinessStatus Status,
    string Code,
    IReadOnlyDictionary<string, string>? Params = null,
    string? Output = null,
    ReadinessFix? Fix = null);

/// <summary>
/// What a check is run on: the project, its current profile, a clean checkout of its default branch at
/// <see cref="Commit"/>, and the name the check's test services take.
/// </summary>
/// <param name="Files">
/// The latest version of the files the factory stores for the project when it reads them from the factory (T-036);
/// null when its skills, prompts and scripts come from the checkout.
/// </param>
/// <param name="Progress">
/// Tells the screen how far the check got: the group a part starts checking now and the items it found so far (null:
/// nobody follows the check).
/// </param>
public sealed record ReadinessContext(
    Project Project, FactoryProfile Profile, string Checkout, string Commit, string ServicesName, Profiles.ProjectFileTree? Files = null,
    Func<ReadinessGroup, IReadOnlyList<ReadinessItem>, CancellationToken, Task>? Progress = null)
{
    /// <summary>The part starts checking <paramref name="group"/>, having found <paramref name="found"/> so far.</summary>
    public Task CheckingAsync(ReadinessGroup group, IReadOnlyList<ReadinessItem> found, CancellationToken cancellationToken) =>
        Progress?.Invoke(group, found, cancellationToken) ?? Task.CompletedTask;
}

/// <summary>A running check (T-035): the group it checks now, the groups it finished, and the items found so far.</summary>
public sealed record ReadinessProgress(ReadinessGroup? Running, IReadOnlyList<ReadinessGroup> Checked, IReadOnlyList<ReadinessItem> Items);


/// <summary>
/// A part of the factory that says what it needs to work for a project (T-035). Each gate, step and gateway checks
/// itself with the code it runs with, so the check never drifts from the real run. A check never calls an agent:
/// it spends no subscription tokens.
/// </summary>
public interface IReadinessCheck
{
    /// <summary>The order the checks run in: quick ones (access, tools) before the full run of the gates.</summary>
    int Order { get; }

    /// <summary>The group the part checks first: the screen shows it as being checked until the part says otherwise.</summary>
    ReadinessGroup FirstGroup { get; }

    Task<IReadOnlyList<ReadinessItem>> CheckAsync(ReadinessContext context, CancellationToken cancellationToken = default);
}

/// <summary>The result of a project's latest readiness check.</summary>
public static class ReadinessVerdict
{
    /// <summary>The worst status of the items: what the screen warns with.</summary>
    public static ReadinessStatus Of(IEnumerable<ReadinessItem> items) =>
        items.Select(i => i.Status).Where(s => s != ReadinessStatus.Off)
            .DefaultIfEmpty(ReadinessStatus.Ok)
            .Max(s => s switch { ReadinessStatus.Failed => 2, ReadinessStatus.Warning => 1, _ => 0 }) switch
        {
            2 => ReadinessStatus.Failed,
            1 => ReadinessStatus.Warning,
            _ => ReadinessStatus.Ok,
        };
}

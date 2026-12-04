using System.Globalization;

namespace Factory.Domain;

/// <summary>
/// The name of a task's branch (T-047): a ticket task goes on the profile's template with the ticket key
/// (<c>feature/ABC-123</c>), a manual task on the name its author gave, anything else on <c>factory/&lt;task&gt;</c>.
/// The name is chosen once, with the base commit; a name already taken gets the first free suffix (<c>-2</c>, <c>-3</c>).
/// </summary>
public static class TaskBranches
{
    public const string KeyPlaceholder = "{key}";

    /// <summary>The template of <c>release.branch</c> when the profile leaves it out.</summary>
    public const string DefaultTemplate = "feature/" + KeyPlaceholder;

    /// <summary>How many suffixed names are tried before giving up: past that something else is wrong.</summary>
    public const int MaxSuffix = 100;

    /// <summary>The branch of a task with neither a ticket nor a name of its own.</summary>
    public static string Default(long taskId) => $"factory/{taskId.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The key of a task's ticket: the issue number of a GitHub issue (<c>owner/repo#123</c>), the key of a Jira ticket
    /// (<c>https://site/browse/ABC-123</c>). Null for a manual task or a reference of another shape.
    /// </summary>
    public static string? TicketKey(TaskSource source, string? externalRef)
    {
        if (externalRef is null)
        {
            return null;
        }

        var key = source switch
        {
            TaskSource.GitHub when externalRef.LastIndexOf('#') is var at and >= 0 => externalRef[(at + 1)..],
            TaskSource.Jira when externalRef.LastIndexOf("/browse/", StringComparison.Ordinal) is var at and >= 0 =>
                externalRef[(at + "/browse/".Length)..].Split('?', '#', '/')[0],
            TaskSource.Jira when !externalRef.Contains('/', StringComparison.Ordinal) => externalRef,
            _ => null,
        };
        return key is { Length: > 0 } && IsValidName(key) ? key : null;
    }

    /// <summary>
    /// The name a task asks for before it is checked against the branches that exist: the template with the ticket key,
    /// the requested name of a manual task, or <see cref="Default"/>.
    /// </summary>
    public static string Desired(TaskSource source, string? externalRef, string? requested, string template, long taskId)
    {
        if (source == TaskSource.Manual)
        {
            return requested is { } name && IsValidName(name) ? name : Default(taskId);
        }

        return TicketKey(source, externalRef) is { } key && TemplateError(template) is null
            ? template.Replace(KeyPlaceholder, key, StringComparison.Ordinal)
            : Default(taskId);
    }

    /// <summary>The <paramref name="attempt"/>-th candidate: the name itself first, then <c>name-2</c>, <c>name-3</c>, …</summary>
    public static string Candidate(string name, int attempt) =>
        attempt <= 1 ? name : $"{name}-{attempt.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Whether <paramref name="name"/> can be created next to the <paramref name="existing"/> branches: git keeps a
    /// branch as a file, so <c>feature</c> and <c>feature/x</c> cannot both exist.
    /// </summary>
    public static BranchUse Use(string name, IEnumerable<string> existing)
    {
        var use = BranchUse.Free;
        foreach (var other in existing)
        {
            if (name.StartsWith(other + "/", StringComparison.Ordinal))
            {
                return BranchUse.Blocked;
            }

            if (other == name || other.StartsWith(name + "/", StringComparison.Ordinal))
            {
                use = BranchUse.Taken;
            }
        }

        return use;
    }

    /// <summary>
    /// Why a <c>release.branch</c> template cannot be used, as a profile error code, or null when it can: it must hold
    /// <c>{key}</c> and give a valid branch name.
    /// </summary>
    public static string? TemplateError(string template)
    {
        if (!template.Contains(KeyPlaceholder, StringComparison.Ordinal))
        {
            return "branch_template_key";
        }

        return IsValidName(template.Replace(KeyPlaceholder, "ABC-123", StringComparison.Ordinal)) ? null : "branch_template_invalid";
    }

    /// <summary>
    /// A branch name git accepts as <c>refs/heads/&lt;name&gt;</c> (the rules of <c>git check-ref-format</c>), and that is
    /// not an option, a full ref or <c>HEAD</c>.
    /// </summary>
    public static bool IsValidName(string name)
    {
        if (name.Length is 0 or > 200 || name.StartsWith('-') || name.StartsWith("refs/", StringComparison.Ordinal) || name == "HEAD"
            || name.StartsWith('/') || name.EndsWith('/') || name.EndsWith('.')
            || name.Contains("..", StringComparison.Ordinal) || name.Contains("//", StringComparison.Ordinal) || name.Contains("@{", StringComparison.Ordinal))
        {
            return false;
        }

        if (name.Any(c => c < 0x20 || c == 0x7f || c is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\'))
        {
            return false;
        }

        return name.Split('/').All(part => !part.StartsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal));
    }
}

/// <summary>Whether a task can have a branch name (T-047).</summary>
public enum BranchUse
{
    Free,

    /// <summary>The name, or a branch under it, exists: the next suffix may be free.</summary>
    Taken,

    /// <summary>A branch the name would be under exists (<c>feature</c> for <c>feature/x</c>): no suffix helps.</summary>
    Blocked,
}

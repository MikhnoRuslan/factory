using System.Text.RegularExpressions;

namespace Factory.Domain.Notifications;

/// <summary>Where a mail about a waiting task is (T-014).</summary>
public enum NotificationStatus
{
    /// <summary>Not sent yet: waits for its turn or for the next attempt after a failure.</summary>
    Pending,

    Sent,

    /// <summary>Every attempt failed; the last error is kept.</summary>
    Failed,

    /// <summary>Not sent, and never will be: <see cref="NotificationSkip"/> says why.</summary>
    Skipped,
}

/// <summary>Why a mail was not sent.</summary>
public enum NotificationSkip
{
    /// <summary>The factory has no Microsoft Graph settings: e-mail is off.</summary>
    NotConfigured,

    /// <summary>The human answered (or the task moved on) before the mail went out.</summary>
    NoLongerWaiting,

    /// <summary>Neither the project nor the factory names anybody to write to.</summary>
    NoRecipients,
}

/// <summary>
/// Rules for the addresses a project's mail goes to. An address is plain ASCII without spaces, angle brackets or
/// separators, so it can go into a mail header as it is: no display names, no lists in one entry.
/// </summary>
public static partial class NotificationRecipients
{
    public const int MaxCount = 50;

    /// <summary>The longest address a mail system takes (RFC 5321 path limit).</summary>
    public const int MaxLength = 254;

    public static bool IsAddress(string? value) =>
        value is { Length: > 0 and <= MaxLength } && Address().IsMatch(value);

    /// <summary>
    /// The addresses trimmed, without empty entries and without repeats (addresses do not differ by case), or the first
    /// problem as an error code: <c>recipients_too_many</c>, or <c>recipient_invalid</c> with the address.
    /// </summary>
    public static (IReadOnlyList<string> Addresses, (string Code, string? Address)? Error) Normalize(IEnumerable<string?> addresses)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in addresses)
        {
            var address = raw?.Trim() ?? "";
            if (address.Length == 0)
            {
                continue;
            }

            if (!IsAddress(address))
            {
                return ([], ("recipient_invalid", address));
            }

            if (seen.Add(address))
            {
                result.Add(address);
            }
        }

        return result.Count > MaxCount ? ([], ("recipients_too_many", null)) : (result, null);
    }

    /// <summary>
    /// Who a mail about a waiting task goes to: the project's own list, or the factory's fallback list when the project
    /// has none, plus the person who created a manual task when their sign-in name is an address.
    /// </summary>
    public static IReadOnlyList<string> For(IReadOnlyList<string> project, IReadOnlyList<string> fallback, string? author)
    {
        var chosen = project.Count > 0 ? project : fallback;
        var all = author is not null && IsAddress(author) ? chosen.Append(author) : chosen;
        return [.. all.Where(IsAddress).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    // A dot-atom local part (no leading, trailing or double dots) @ domain labels that neither start nor end with a
    // hyphen, in printable ASCII without the characters that separate or quote addresses in a header.
    [GeneratedRegex("""^[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+(\.[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+)*@[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+$""")]
    private static partial Regex Address();
}

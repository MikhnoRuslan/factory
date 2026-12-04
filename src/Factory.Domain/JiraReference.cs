using System.Text.RegularExpressions;

namespace Factory.Domain;

/// <summary>
/// The external reference of a task taken from a Jira issue (T-013): the issue's browse URL
/// <c>https://&lt;site&gt;/browse/&lt;KEY&gt;</c>, so a person can open it and the factory can read the key back.
/// </summary>
public static partial class JiraReference
{
    public static string BrowseUrl(Uri site, string key) => $"{site.GetLeftPart(UriPartial.Authority)}/browse/{key}";

    /// <summary>The issue key (<c>ORD-123</c>) at the end of a browse URL, or a bare key; null for anything else.</summary>
    public static string? KeyOf(string? reference)
    {
        var match = reference is null ? null : KeyAtEnd().Match(reference.Trim());
        return match is { Success: true } ? match.Groups["key"].Value : null;
    }

    /// <summary>A Jira project key such as <c>ORD</c>: a letter, then letters, digits or underscores.</summary>
    public static bool IsProjectKey(string? key) => key is not null && ProjectKey().IsMatch(key);

    [GeneratedRegex(@"(?:^|/browse/)(?<key>[A-Z][A-Z0-9_]+-[0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyAtEnd();

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectKey();
}

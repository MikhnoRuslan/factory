using System.Text.RegularExpressions;

namespace TextUtils;

/// <summary>URL slugs: lower-case words joined by dashes, at most <see cref="MaxLength"/> characters.</summary>
public static partial class Slug
{
    public const int MaxLength = 50;

    public static string Create(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var slug = NotWord().Replace(text.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length <= MaxLength)
        {
            return slug;
        }

        // Cut at the last dash within the limit, so no word is cut in half; one long first word is cut at the limit.
        var cut = slug.LastIndexOf('-', MaxLength);
        return cut > 0 ? slug[..cut] : slug[..MaxLength];
    }

    [GeneratedRegex("[^a-z]+")]
    private static partial Regex NotWord();
}

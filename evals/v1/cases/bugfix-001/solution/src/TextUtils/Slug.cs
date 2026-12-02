using System.Text.RegularExpressions;

namespace TextUtils;

/// <summary>URL slugs: lower-case words joined by dashes.</summary>
public static partial class Slug
{
    public static string Create(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var slug = NotWord().Replace(text.ToLowerInvariant(), "-");
        return slug.Trim('-');
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotWord();
}

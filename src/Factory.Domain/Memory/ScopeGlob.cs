using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Domain.Memory;

/// <summary>
/// The glob paths of a fact's <c>scope</c>: <c>**</c> crosses folders, <c>*</c> and <c>?</c> stay inside one; a path
/// without wildcards also covers everything under it, as a folder.
/// </summary>
public static class ScopeGlob
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    public static bool Matches(string glob, string path)
    {
        var pattern = Normalize(glob);
        var file = Normalize(path);
        if (pattern.Length == 0 || file.Length == 0)
        {
            return false;
        }

        return HasWildcard(pattern)
            ? Cache.GetOrAdd(pattern, Compile).IsMatch(file)
            : file == pattern || file.StartsWith(pattern + "/", StringComparison.Ordinal);
    }

    /// <summary>Whether any of the paths falls under any of the globs.</summary>
    public static bool Overlaps(IEnumerable<string> scope, IReadOnlyCollection<string> paths) =>
        scope.Any(glob => paths.Any(path => Matches(glob, path)));

    public static string Normalize(string path)
    {
        var value = path.Trim().Replace('\\', '/');
        while (value.StartsWith("./", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        return value.TrimStart('/').TrimEnd('/');
    }

    private static bool HasWildcard(string pattern) => pattern.IndexOfAny(['*', '?']) >= 0;

    private static Regex Compile(string pattern)
    {
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                // "**/" is any number of folders, none included; "**" at the end is anything.
                if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                {
                    regex.Append("(?:.*/)?");
                    i += 2;
                }
                else
                {
                    regex.Append(".*");
                    i++;
                }
            }
            else if (c == '*')
            {
                regex.Append("[^/]*");
            }
            else if (c == '?')
            {
                regex.Append("[^/]");
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }

        // Singleline: a file name with a newline in it is still under the folder.
        return new Regex(regex.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromMilliseconds(200));
    }
}

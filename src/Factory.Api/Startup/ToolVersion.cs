using System.Globalization;
using System.Text.RegularExpressions;

namespace Factory.Api.Startup;

/// <summary>A dotted version taken from a CLI's <c>--version</c> output (missing parts count as zero).</summary>
public static partial class ToolVersion
{
    public const string Pattern = @"^\d{1,9}(\.\d{1,9}){0,2}$";

    /// <summary>
    /// The first version-looking token: "2.1.332 (Claude Code)", "codex-cli 0.172.0",
    /// "git version 2.56.1.windows.1", "podman version 4.8.3".
    /// </summary>
    public static Version? Find(string output)
    {
        var match = VersionToken().Match(output);
        return match.Success ? Parse(match.Value) : null;
    }

    public static Version Parse(string value)
    {
        var parts = value.Split('.').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToList();
        while (parts.Count < 3)
        {
            parts.Add(0);
        }

        return new Version(parts[0], parts[1], parts[2]);
    }

    // Up to nine digits per part, so a part always fits an int; never starts in the middle of a longer number.
    [GeneratedRegex(@"(?<![\d.])\d{1,9}\.\d{1,9}(\.\d{1,9})?(?![\d])")]
    private static partial Regex VersionToken();
}

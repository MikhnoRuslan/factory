using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Factory.Domain.Profiles;

/// <summary>
/// Finds credentials in a profile and in the other files of <c>.factory/</c>: secrets never live in the repository
/// (ADR-0009), so a hit fails the import. Errors name the kind of secret, never its value. Placeholders such as
/// <c>${GITHUB_TOKEN}</c> and the throwaway passwords of test services (<c>Password=test</c>) are not secrets.
/// </summary>
public static partial class SecretScanner
{
    private static readonly (string Kind, Regex Pattern)[] Tokens =
    [
        ("private_key", PrivateKey()),
        ("github_token", GitHubToken()),
        ("aws_access_key", AwsAccessKey()),
        ("slack_token", SlackToken()),
        ("atlassian_token", AtlassianToken()),
        ("api_key", ProviderApiKey()),
        ("jwt", Jwt()),
    ];

    /// <summary>String values of a profile document; a variable in <c>environment.services.env</c> named like a
    /// credential must not carry a literal value either.</summary>
    public static IReadOnlyList<ProfileError> ScanDocument(JsonNode? document, SourceMap? map = null)
    {
        map ??= SourceMap.Empty;
        var errors = new List<ProfileError>();
        Walk(document, "", (path, value) =>
        {
            var kind = TokenKind(value) ?? (IsEnvVariable(path, out var name) ? CredentialAssignment(name, value) : null);
            if (kind is not null)
            {
                errors.Add(Error(path, kind, map.LineOf(path)));
            }
        });
        return errors;
    }

    /// <summary>
    /// A text file of <c>.factory/</c>, by its path relative to that folder. Assignments (<c>API_TOKEN=...</c>) are
    /// judged in scripts only: in prompts and skills "token: ..." is prose.
    /// </summary>
    public static IReadOnlyList<ProfileError> ScanFile(string path, string text)
    {
        var errors = new List<ProfileError>();
        var prose = path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var kind = TokenKind(line);
            if (kind is null && !prose && AssignmentInScript().Match(line) is { Success: true } match)
            {
                kind = CredentialAssignment(match.Groups["name"].Value, match.Groups["value"].Value);
            }

            if (kind is not null)
            {
                errors.Add(Error(path, kind, i + 1));
            }
        }

        return errors;
    }

    private static string? TokenKind(string value) =>
        Tokens.FirstOrDefault(t => t.Pattern.IsMatch(value)).Kind;

    private static string? CredentialAssignment(string name, string value)
    {
        var literal = value.Trim().Trim('"', '\'');
        if (ConnectionPassword().Match(literal) is { Success: true } connection)
        {
            // A connection string: only its password matters, and test services on this machine have throwaway ones.
            return !LocalHost().IsMatch(literal) && IsLiteralSecret(connection.Groups["password"].Value) ? "credential" : null;
        }

        return CredentialName().IsMatch(name) && IsLiteralSecret(literal) ? "credential" : null;
    }

    /// <summary>Long enough to be real, one word (prose has spaces), and not a placeholder.</summary>
    private static bool IsLiteralSecret(string value) =>
        value.Length >= 8 && !value.Any(char.IsWhiteSpace) && !Placeholder().IsMatch(value);

    private static bool IsEnvVariable(string path, out string name)
    {
        const string prefix = "environment.services.env.";
        name = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : "";
        return name.Length > 0;
    }

    private static ProfileError Error(string path, string kind, int? line) =>
        new(path, ProfileErrorCodes.SecretFound, new Dictionary<string, object> { ["kind"] = kind }, line);

    private static void Walk(JsonNode? node, string path, Action<string, string> visit)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    Walk(value, ProfilePath.Property(path, key), visit);
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    Walk(array[i], ProfilePath.Index(path, i), visit);
                }

                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                visit(path, text);
                break;
        }
    }

    [GeneratedRegex("-----BEGIN [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"\b(gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,})")]
    private static partial Regex GitHubToken();

    [GeneratedRegex(@"\b(AKIA|ASIA)[0-9A-Z]{16}\b")]
    private static partial Regex AwsAccessKey();

    [GeneratedRegex(@"\bxox[abprs]-[A-Za-z0-9-]{10,}")]
    private static partial Regex SlackToken();

    [GeneratedRegex(@"\b(ATATT|ATBB)[A-Za-z0-9_=-]{20,}")]
    private static partial Regex AtlassianToken();

    [GeneratedRegex(@"\bsk-(ant-|proj-)?[A-Za-z0-9_-]{20,}")]
    private static partial Regex ProviderApiKey();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}")]
    private static partial Regex Jwt();

    [GeneratedRegex("(?i)(token|secret|passw(or)?d|api_?key|private_?key|credential)")]
    private static partial Regex CredentialName();

    [GeneratedRegex(@"[{$<]")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"(?i)(^|;)\s*(password|pwd)\s*=\s*(?<password>[^;]*)")]
    private static partial Regex ConnectionPassword();

    [GeneratedRegex(@"(?i)(host|server|data source)\s*=\s*(localhost|127\.0\.0\.1|\[?::1\]?)\b|\{[\w-]+:\d+\}")]
    private static partial Regex LocalHost();

    // The value is the first word or quoted string; a trailing "# comment" is not part of it.
    [GeneratedRegex(@"^\s*(export\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*[:=]\s*(?<value>""[^""]*""|'[^']*'|[^\s#]+)")]
    private static partial Regex AssignmentInScript();
}

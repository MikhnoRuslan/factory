using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Domain.Variables;

/// <summary>
/// An environment variable the factory sets for a project's commands (T-045): restore, build, the test gates and the
/// test services, and the agents' sessions when <paramref name="ForAgents"/>. Kept in the factory, never in the
/// repository; a <paramref name="Secret"/> value is never shown again once saved and is masked in command output.
/// </summary>
public sealed record ProjectVariable(string Name, string Value, bool Secret, bool ForAgents);

/// <summary>Rules for a project's variables: names, limits, what the factory keeps for itself, and masking.</summary>
public static partial class ProjectVariables
{
    public const int MaxCount = 200;
    public const int MaxNameLength = 128;
    public const int MaxValueLength = 32_768;

    /// <summary>What a secret value turns into in command output.</summary>
    public const string Masked = "***";

    /// <summary>Shorter secrets are not masked: a two-letter value would blank out half of any output.</summary>
    public const int MinMaskedLength = 4;

    /// <summary>
    /// Names the factory sets for the project's commands or its agents itself, keeps away from them, or that change how
    /// a program starts (the agent CLI, the shell, the container engine) before it applies its own settings.
    /// </summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CI", "DOCKER_HOST", "TESTCONTAINERS_RYUK_DISABLED", "MSBUILDDISABLENODEREUSE", "DOTNET_CLI_USE_MSBUILD_SERVER",
        "DOTNET_NOLOGO", "DOTNET_CLI_TELEMETRY_OPTOUT", "PATH", "PATHEXT", "HOME", "USERPROFILE", "TEMP", "TMP",
        "COMSPEC", "SHELL", "SYSTEMROOT", "WINDIR", "PSMODULEPATH", "NODE_OPTIONS", "NODE_PATH", "LD_PRELOAD", "LD_LIBRARY_PATH",
        "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN",
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "OPENAI_API_KEY", "OPENAI_BASE_URL",
    };

    private static readonly string[] ReservedPrefixes = ["FACTORY_", "Factory__", "COMPOSE_", "CLAUDE_", "CODEX_", "GIT_", "DYLD_", "DOTNET_STARTUP_HOOKS"];

    /// <summary>The first problem of a set of variables as an error code, or null when it is valid.</summary>
    public static (string Code, string? Name)? Validate(IReadOnlyList<ProjectVariable> variables)
    {
        if (variables.Count > MaxCount)
        {
            return ("variables_too_many", null);
        }

        // Windows reads environment names without case: Db and DB would be one variable there.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in variables)
        {
            if (variable.Name.Length > MaxNameLength || !Name().IsMatch(variable.Name))
            {
                return ("variable_name_invalid", variable.Name);
            }

            if (IsReserved(variable.Name))
            {
                return ("variable_name_reserved", variable.Name);
            }

            if (!seen.Add(variable.Name))
            {
                return ("variable_duplicate", variable.Name);
            }

            if (variable.Value.Length > MaxValueLength || variable.Value.Contains('\0', StringComparison.Ordinal))
            {
                return ("variable_value_invalid", variable.Name);
            }
        }

        return null;
    }

    public static bool IsReserved(string name) =>
        Reserved.Contains(name) || ReservedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>The values to mask in output: the secrets long enough to be told apart, longest first.</summary>
    public static IReadOnlyList<string> SecretValues(IEnumerable<ProjectVariable> variables) =>
        [.. variables.Where(v => v.Secret && v.Value.Length >= MinMaskedLength).Select(v => v.Value).Distinct(StringComparer.Ordinal)
            .OrderByDescending(v => v.Length)];

    /// <summary>The text with every secret value replaced by <see cref="Masked"/>.</summary>
    public static string Mask(string text, IReadOnlyCollection<string>? secrets)
    {
        if (secrets is null || secrets.Count == 0 || text.Length == 0)
        {
            return text;
        }

        foreach (var secret in secrets.OrderByDescending(s => s.Length))
        {
            if (secret.Length >= MinMaskedLength)
            {
                text = text.Replace(secret, Masked, StringComparison.Ordinal);
            }
        }

        return text;
    }

    /// <summary>
    /// Names, values and flags in one text, in name order: what a keyed digest of the set is taken of, so a cached result
    /// computed with other variables (a baseline) is not reused.
    /// </summary>
    public static string Canonical(IEnumerable<ProjectVariable> variables)
    {
        var text = new StringBuilder();
        foreach (var variable in variables.OrderBy(v => v.Name, StringComparer.Ordinal))
        {
            text.Append(variable.Name).Append('\0').Append(variable.Value).Append('\0')
                .Append(variable.Secret ? '1' : '0').Append(variable.ForAgents ? '1' : '0').Append('\0');
        }

        return text.ToString();
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Name();
}

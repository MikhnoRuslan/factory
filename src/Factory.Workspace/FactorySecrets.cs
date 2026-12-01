namespace Factory.Workspace;

/// <summary>
/// The factory's own secrets in its environment: its configuration (SCM tokens, the database connection string) and
/// SCM tokens of the shell it was started from. Whatever runs the project's or an agent's code in a worktree (agents,
/// restore, build, tests) must not inherit them.
/// </summary>
public static class FactorySecrets
{
    public static readonly string[] Names = ["GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN"];

    /// <summary>
    /// Prefixes of the factory's configuration in environment variables (<c>Factory__Scm__GitHub__Token</c>), including
    /// the connection string forms ASP.NET Core also reads (<c>CUSTOMCONNSTR_FactoryDb</c>).
    /// </summary>
    public static readonly string[] Prefixes =
    [
        "Factory__", "ConnectionStrings__",
        "CUSTOMCONNSTR_", "SQLCONNSTR_", "SQLAZURECONNSTR_", "MYSQLCONNSTR_", "POSTGRESQLCONNSTR_",
    ];

    /// <summary>Marks every secret of the current process for removal (a null value, as <see cref="ProcessSpec"/> expects).</summary>
    public static Dictionary<string, string?> Remove(Dictionary<string, string?> variables)
    {
        foreach (var name in Names)
        {
            variables[name] = null;
        }

        foreach (var name in Environment.GetEnvironmentVariables().Keys.OfType<string>())
        {
            if (Prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                variables[name] = null;
            }
        }

        return variables;
    }
}

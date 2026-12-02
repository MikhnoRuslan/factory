namespace Factory.Api.Startup;

public enum FactoryMode
{
    /// <summary>One user on their own machine: no sign-in, the API listens on loopback only (ADR-0017).</summary>
    Local,

    /// <summary>Shared server: sign-in through Entra ID (T-025).</summary>
    Server,
}

/// <summary>The <c>Factory</c> configuration section.</summary>
public sealed class FactoryOptions
{
    public const string Section = "Factory";

    public FactoryMode Mode { get; set; } = FactoryMode.Local;

    /// <summary>
    /// Folder for raw agent logs, worktrees and the agents' own profiles. Defaults to the user's local application
    /// data folder (<c>%LOCALAPPDATA%\DarkFactory</c> on Windows, <c>~/.local/share/DarkFactory</c> on Linux).
    /// </summary>
    public string DataDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DarkFactory");

    public ToolOptions Git { get; set; } = new() { Command = "git", MinVersion = "2.40.0" };

    /// <summary>Container engine for acceptance environments: podman, or docker (ADR-0013).</summary>
    public ToolOptions ContainerEngine { get; set; } = new() { Command = "podman", MinVersion = "4.0.0" };

    public ClaudeOptions Claude { get; set; } = new();

    public CodexOptions Codex { get; set; } = new();

    public StartupOptions Startup { get; set; } = new();

    /// <summary>
    /// Folder of the built UI (<c>npm run build:api</c>, <c>src/Factory.Web/dist-api</c>) that the API serves on its own
    /// port; empty, or a folder without <c>index.html</c>, serves no UI (the Vite dev server does, T-022).
    /// </summary>
    public string? WebRoot { get; set; }

    /// <summary>The UI folder used when <see cref="WebRoot"/> is not set: <c>./factory.ps1 up</c> points it at the repo's build.</summary>
    public string? DefaultWebRoot { get; set; }

    public string? ResolveWebRoot() => string.IsNullOrWhiteSpace(WebRoot) ? DefaultWebRoot : WebRoot;

    /// <summary>Claude Code profile folder; empty means <c>DataDirectory/claude</c>.</summary>
    public string ResolveClaudeConfigDir() =>
        string.IsNullOrWhiteSpace(Claude.ConfigDir) ? Path.Combine(DataDirectory, "claude") : Claude.ConfigDir;

    /// <summary>Codex home folder; empty means <c>DataDirectory/codex</c>.</summary>
    public string ResolveCodexHome() =>
        string.IsNullOrWhiteSpace(Codex.Home) ? Path.Combine(DataDirectory, "codex") : Codex.Home;
}

/// <summary>An external CLI the factory runs, with the version range it was verified with.</summary>
public class ToolOptions
{
    /// <summary>Executable name on PATH or a full path.</summary>
    public string Command { get; set; } = "";

    /// <summary>Lowest accepted version, inclusive.</summary>
    public string MinVersion { get; set; } = "0.0.0";

    /// <summary>Optional upper bound, exclusive: a CLI release that changes its stream format must be verified first.</summary>
    public string? MaxVersion { get; set; }
}

public sealed class ClaudeOptions : ToolOptions
{
    public ClaudeOptions()
    {
        Command = "claude";
        MinVersion = "2.1.332";
        MaxVersion = "3.0.0";
    }

    /// <summary>
    /// The factory's own Claude Code profile (<c>CLAUDE_CONFIG_DIR</c>), so the user's MCP servers, plugins, skills
    /// and global CLAUDE.md do not leak into runs (PoC-1).
    /// </summary>
    public string? ConfigDir { get; set; }
}

public sealed class CodexOptions : ToolOptions
{
    public CodexOptions()
    {
        Command = "codex";
        MinVersion = "0.172.0";
        MaxVersion = "1.0.0";
    }

    /// <summary>The factory's own Codex home (<c>CODEX_HOME</c>).</summary>
    public string? Home { get; set; }
}

public sealed class StartupOptions
{
    /// <summary>Check git, the container engine and the agent CLIs before serving.</summary>
    public bool CheckEnvironment { get; set; } = true;

    /// <summary>Apply pending Factory DB migrations before serving.</summary>
    public bool MigrateDatabase { get; set; } = true;
}

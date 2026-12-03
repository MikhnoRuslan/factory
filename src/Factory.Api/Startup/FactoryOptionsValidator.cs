using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Factory.Api.Startup;

/// <summary>Rejects a configuration the factory cannot run with, naming the exact key to fix.</summary>
public sealed class FactoryOptionsValidator : IValidateOptions<FactoryOptions>
{
    public ValidateOptionsResult Validate(string? name, FactoryOptions options)
    {
        var errors = new List<string>();

        // A number that binds to no defined mode is refused: only Local runs without sign-in, only Server with it.
        if (!Enum.IsDefined(options.Mode))
        {
            errors.Add($"Factory:Mode = {options.Mode} is not a mode: use Local or Server.");
        }
        else if (options.Mode == FactoryMode.Server)
        {
            ValidateAuth(errors, options.Auth);
        }

        if (string.IsNullOrWhiteSpace(options.DataDirectory))
        {
            errors.Add("Factory:DataDirectory is empty.");
        }

        ValidateTool(errors, "Git", options.Git);
        ValidateTool(errors, "ContainerEngine", options.ContainerEngine);
        ValidateTool(errors, "Claude", options.Claude);
        ValidateTool(errors, "Codex", options.Codex);

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    /// <summary>Server mode does not start without the app registration it signs people in with (ADR-0017).</summary>
    private static void ValidateAuth(List<string> errors, AuthOptions? auth)
    {
        if (auth is null)
        {
            errors.Add("Factory:Auth is missing: server mode signs people in through Entra ID.");
            return;
        }

        foreach (var (key, value) in new[] { ("TenantId", auth.TenantId), ("ClientId", auth.ClientId), ("ClientSecret", auth.ClientSecret) })
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                errors.Add($"Factory:Auth:{key} is empty: server mode signs people in through Entra ID.");
            }
        }

        if (!Uri.TryCreate(auth.Instance, UriKind.Absolute, out var instance) || instance.Scheme != Uri.UriSchemeHttps)
        {
            errors.Add($"Factory:Auth:Instance '{auth.Instance}' is not an https address.");
        }

        if (auth.SessionLifetime <= TimeSpan.Zero)
        {
            errors.Add("Factory:Auth:SessionLifetime must be positive.");
        }
    }

    private static void ValidateTool(List<string> errors, string key, ToolOptions? tool)
    {
        if (tool is null)
        {
            errors.Add($"Factory:{key} is missing.");
            return;
        }

        if (string.IsNullOrWhiteSpace(tool.Command))
        {
            errors.Add($"Factory:{key}:Command is empty.");
        }

        if (!Regex.IsMatch(tool.MinVersion, ToolVersion.Pattern))
        {
            errors.Add($"Factory:{key}:MinVersion '{tool.MinVersion}' is not a version like 1.2.3.");
            return;
        }

        if (tool.MaxVersion is not null)
        {
            if (!Regex.IsMatch(tool.MaxVersion, ToolVersion.Pattern))
            {
                errors.Add($"Factory:{key}:MaxVersion '{tool.MaxVersion}' is not a version like 1.2.3.");
            }
            else if (ToolVersion.Parse(tool.MaxVersion) <= ToolVersion.Parse(tool.MinVersion))
            {
                errors.Add($"Factory:{key}:MaxVersion must be above MinVersion.");
            }
        }
    }
}

using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Factory.Api.Startup;

/// <summary>Rejects a configuration the factory cannot run with, naming the exact key to fix.</summary>
public sealed class FactoryOptionsValidator : IValidateOptions<FactoryOptions>
{
    public ValidateOptionsResult Validate(string? name, FactoryOptions options)
    {
        var errors = new List<string>();

        // Anything but Local is refused, including a number that binds to no defined mode: only Local is safe without sign-in.
        if (options.Mode != FactoryMode.Local)
        {
            errors.Add($"Factory:Mode = {options.Mode} is not available: server mode needs Entra ID sign-in, which is not implemented yet (T-025). Use Local.");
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

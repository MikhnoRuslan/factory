using System.Text.Json;
using Json.Schema;

namespace AgentRunner.Poc.Agents;

/// <summary>Factory-side validation of the agent result. The CLIs validate too, but the factory must not trust them.</summary>
public sealed class StepResultValidator(string schemaText)
{
    private readonly JsonSchema _schema = JsonSchema.FromText(schemaText);

    public static StepResultValidator FromFile(string path) => new(File.ReadAllText(path));

    public (bool IsValid, string? Error) Validate(JsonElement? result)
    {
        if (result is null)
        {
            return (false, "no structured output");
        }

        var evaluation = _schema.Evaluate(result.Value, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (evaluation.IsValid)
        {
            return (true, null);
        }

        var errors = evaluation.Details?
            .Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation}: {e.Value}"))
            .ToList() ?? [];
        return (false, errors.Count > 0 ? string.Join("; ", errors) : "schema validation failed");
    }
}

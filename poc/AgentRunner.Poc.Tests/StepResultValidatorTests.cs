using System.Text.Json;
using AgentRunner.Poc.Agents;

namespace AgentRunner.Poc.Tests;

public class StepResultValidatorTests
{
    private static readonly StepResultValidator Validator =
        StepResultValidator.FromFile(Path.Combine(AppContext.BaseDirectory, "schemas", "step-result.schema.json"));

    [Fact]
    public void Valid_result_passes()
    {
        var (isValid, error) = Validator.Validate(Parse("""{"status":"done","summary":"ok","files_changed":["a.cs"],"rules_marker":"x"}"""));

        Assert.True(isValid, error);
    }

    [Theory]
    [InlineData("""{"status":"done","summary":"ok","files_changed":[]}""")]
    [InlineData("""{"status":"maybe","summary":"ok","files_changed":[],"rules_marker":"x"}""")]
    [InlineData("""{"status":"done","summary":"ok","files_changed":[],"rules_marker":"x","extra":1}""")]
    public void Invalid_result_fails(string json)
    {
        var (isValid, error) = Validator.Validate(Parse(json));

        Assert.False(isValid);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Missing_result_fails()
    {
        Assert.False(Validator.Validate(null).IsValid);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}

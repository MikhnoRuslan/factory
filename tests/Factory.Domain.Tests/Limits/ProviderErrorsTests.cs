using Factory.Domain.Limits;

namespace Factory.Domain.Tests.Limits;

/// <summary>What an agent CLI's error says about its provider (T-037): only repeatable errors make a step wait.</summary>
public sealed class ProviderErrorsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("You've hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro), visit https://chatgpt.com/codex/settings/usage to purchase more credits or try again in 2 days 3 hours 5 minutes.", null)]
    [InlineData("Quota exceeded. Check your plan and billing details.", null)]
    [InlineData("You have run out of credits.", null)]
    [InlineData("stream error", "usage_limit_reached")]
    [InlineData("request failed", "insufficient_quota")]
    [InlineData("exceeded retry limit, last status: 429 Too Many Requests", null)]
    [InlineData("API Error: Rate limit reached", null)]
    public void Credits_quota_and_429_are_a_limit(string message, string? type)
    {
        Assert.Equal(ProviderErrorKind.Limit, ProviderErrors.Classify(message, type));
        Assert.True(ProviderErrors.IsRepeatable(ProviderErrors.Classify(message, type)));
    }

    [Theory]
    [InlineData("API Error: 529 {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}")]
    [InlineData("unexpected status 503 Service Unavailable")]
    [InlineData("Selected model is at capacity. Please try a different model.")]
    public void Overload_and_503_are_transient(string message)
    {
        Assert.Equal(ProviderErrorKind.Transient, ProviderErrors.Classify(message));
        Assert.True(ProviderErrors.IsRepeatable(ProviderErrorKind.Transient));
    }

    [Theory]
    [InlineData("Invalid API key · Please run /login", ProviderErrorKind.Auth)]
    [InlineData("unexpected status 401 Unauthorized: token expired", ProviderErrorKind.Auth)]
    [InlineData("Your access token could not be refreshed because your refresh token was already used.", ProviderErrorKind.Auth)]
    [InlineData("Codex ran out of room in the model's context window. Start a new thread.", ProviderErrorKind.ContextOverflow)]
    [InlineData("Prompt is too long", ProviderErrorKind.ContextOverflow)]
    [InlineData("API Error: Claude's response exceeded the 32000 output token maximum.", ProviderErrorKind.Truncated)]
    [InlineData("Incomplete response returned, reason: max_output_tokens", ProviderErrorKind.Truncated)]
    [InlineData("error_during_execution", ProviderErrorKind.None)]
    [InlineData("The credit note test failed", ProviderErrorKind.None)]
    [InlineData("RateLimitTests.Retries_after_a_429_response failed", ProviderErrorKind.None)]
    [InlineData("QuotaValidator.cs(503,12): error CS0103: The name 'usage' does not exist", ProviderErrorKind.None)]
    [InlineData("Orders.cs:401: unused variable", ProviderErrorKind.None)]
    public void Login_errors_and_a_full_context_are_not_limits(string message, ProviderErrorKind kind)
    {
        Assert.Equal(kind, ProviderErrors.Classify(message));
        Assert.False(ProviderErrors.IsRepeatable(kind));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_text_is_nothing(string? message) => Assert.Equal(ProviderErrorKind.None, ProviderErrors.Classify(message));

    [Fact]
    public void A_limit_resets_when_the_error_says()
    {
        Assert.Equal(Now.AddDays(2).AddHours(3).AddMinutes(5), ProviderErrors.ResetsAt("Try again in 2 days 3 hours 5 minutes.", Now));
        Assert.Equal(Now.AddSeconds(45), ProviderErrors.ResetsAt("rate limited, try again in 45s", Now));
        Assert.Equal(Now.AddSeconds(3600), ProviderErrors.ResetsAt("{\"type\":\"usage_limit_reached\",\"resets_in_seconds\":3600}", Now));
        Assert.Null(ProviderErrors.ResetsAt("Quota exceeded. Check your plan and billing details.", Now));
    }

    [Theory]
    [InlineData("codex AgentError: You've hit your usage limit.", true)]
    [InlineData("claude AgentError: Invalid API key · Please run /login", true)]
    [InlineData("codex AgentError: Prompt is too long", false)]
    [InlineData("implement failed 3 times: the build failed", false)]
    public void Provider_failures_are_told_from_the_task_s_own(string message, bool provider) =>
        Assert.Equal(provider, ProviderErrors.IsProviderFailure(message));
}

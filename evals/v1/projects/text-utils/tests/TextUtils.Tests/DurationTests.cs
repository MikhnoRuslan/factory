namespace TextUtils.Tests;

public sealed class DurationTests
{
    [Theory]
    [InlineData("1h 30m", 90)]
    [InlineData("45m", 45)]
    [InlineData("2h", 120)]
    public void Parses_hours_and_minutes(string text, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), Duration.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("90")]
    [InlineData("1x")]
    public void Rejects_what_is_not_a_duration(string text) =>
        Assert.Throws<FormatException>(() => Duration.Parse(text));

    [Fact]
    public void Formats_what_it_parses() =>
        Assert.Equal("1h 30m", Duration.Format(Duration.Parse("90m")));
}

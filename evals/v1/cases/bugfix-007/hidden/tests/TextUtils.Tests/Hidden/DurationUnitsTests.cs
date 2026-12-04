namespace TextUtils.Tests.Hidden;

public sealed class DurationUnitsTests
{
    [Theory]
    [InlineData("1H 30M", 90)]
    [InlineData("2H", 120)]
    [InlineData("1h 30M", 90)]
    [InlineData("45m", 45)]
    public void Units_are_read_without_regard_to_case(string text, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), Duration.Parse(text));

    [Theory]
    [InlineData("1X")]
    [InlineData("90")]
    [InlineData("")]
    public void Unknown_units_are_still_rejected(string text) =>
        Assert.Throws<FormatException>(() => Duration.Parse(text));

    [Fact]
    public void Format_writes_lower_case_units() =>
        Assert.Equal("1h 30m", Duration.Format(Duration.Parse("1H 30M")));
}

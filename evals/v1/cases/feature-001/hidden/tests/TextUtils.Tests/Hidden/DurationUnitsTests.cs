namespace TextUtils.Tests.Hidden;

public sealed class DurationUnitsTests
{
    [Fact]
    public void Days_and_seconds_are_read() =>
        Assert.Equal(new TimeSpan(1, 2, 30, 15), Duration.Parse("1d 2h 30m 15s"));

    [Fact]
    public void Parts_may_come_in_any_order() =>
        Assert.Equal(new TimeSpan(0, 1, 0, 45), Duration.Parse("45s 1h"));

    [Theory]
    [InlineData("1h 2h")]
    [InlineData("1d 1d")]
    [InlineData("3w")]
    public void A_unit_twice_or_an_unknown_unit_is_an_error(string text) =>
        Assert.Throws<FormatException>(() => Duration.Parse(text));

    [Theory]
    [InlineData(1, 2, 30, 15, "1d 2h 30m 15s")]
    [InlineData(2, 0, 0, 0, "2d")]
    [InlineData(0, 0, 0, 45, "45s")]
    [InlineData(0, 1, 30, 0, "1h 30m")]
    [InlineData(0, 0, 0, 0, "0m")]
    public void Format_writes_every_unit_largest_first(int days, int hours, int minutes, int seconds, string text) =>
        Assert.Equal(text, Duration.Format(new TimeSpan(days, hours, minutes, seconds)));
}

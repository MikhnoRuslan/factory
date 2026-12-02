namespace InvoiceKit.Tests;

public sealed class MoneyTests
{
    [Theory]
    [InlineData("10.02", "10.00")]
    [InlineData("10.03", "10.05")]
    [InlineData("10.07", "10.05")]
    [InlineData("10.08", "10.10")]
    public void Totals_round_to_five_rappen(string amount, string rounded) =>
        Assert.Equal(decimal.Parse(rounded, System.Globalization.CultureInfo.InvariantCulture), Money.RoundToFiveRappen(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void A_half_rappen_rounds_up() => Assert.Equal(0.41m, Money.RoundToRappen(0.405m));

    [Fact]
    public void Amounts_are_written_with_two_decimals() => Assert.Equal("CHF 1234.50", Money.Format(1234.5m));
}

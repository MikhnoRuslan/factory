namespace InvoiceKit.Tests;

public sealed class VatCalculatorTests
{
    [Fact]
    public void Vat_is_net_times_rate() => Assert.Equal(8.10m, VatCalculator.VatOf(100m, VatCalculator.StandardRate));

    [Fact]
    public void A_half_rappen_of_vat_rounds_away_from_zero()
    {
        Assert.Equal(0.41m, VatCalculator.VatOf(5m, 0.081m));
        Assert.Equal(-0.41m, VatCalculator.VatOf(-5m, 0.081m));
    }

    [Fact]
    public void Gross_adds_the_rounded_vat()
    {
        Assert.Equal(108.10m, VatCalculator.GrossOf(100m, 0.081m));
        Assert.Equal(5.41m, VatCalculator.GrossOf(5m, 0.081m));
    }

    [Theory]
    [InlineData(108.10, 0.081, 100.00)]
    [InlineData(102.60, 0.026, 100.00)]
    public void Net_is_taken_back_out_of_gross(double gross, double rate, double net) =>
        Assert.Equal((decimal)net, VatCalculator.NetOf((decimal)gross, (decimal)rate));

    [Fact]
    public void Net_from_gross_is_rounded_to_the_rappen() => Assert.Equal(9.25m, VatCalculator.NetOf(10m, 0.081m));

    [Fact]
    public void A_zero_rate_gives_no_vat() => Assert.Equal(0m, VatCalculator.VatOf(100m, 0m));

    [Theory]
    [InlineData(-0.081)]
    [InlineData(-0.5)]
    [InlineData(1.01)]
    [InlineData(8.1)]
    public void Rates_outside_zero_to_one_are_refused(double rate)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VatCalculator.VatOf(100m, (decimal)rate));
        Assert.Throws<ArgumentOutOfRangeException>(() => VatCalculator.NetOf(100m, (decimal)rate));
    }
}

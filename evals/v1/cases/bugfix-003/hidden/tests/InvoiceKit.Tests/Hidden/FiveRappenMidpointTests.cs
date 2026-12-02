using System.Globalization;

namespace InvoiceKit.Tests.Hidden;

public sealed class FiveRappenMidpointTests
{
    [Theory]
    [InlineData("10.025", "10.05")]
    [InlineData("10.075", "10.10")]
    [InlineData("0.025", "0.05")]
    [InlineData("-10.025", "-10.05")]
    [InlineData("10.02", "10.00")]
    [InlineData("10.03", "10.05")]
    [InlineData("-10.07", "-10.05")]
    public void A_midpoint_rounds_away_from_zero(string amount, string rounded) =>
        Assert.Equal(decimal.Parse(rounded, CultureInfo.InvariantCulture), Money.RoundToFiveRappen(decimal.Parse(amount, CultureInfo.InvariantCulture)));

    [Fact]
    public void The_invoice_total_rounds_the_midpoint_up()
    {
        var invoice = new Invoice("Acme Trading AG", new DateOnly(2026, 3, 15));
        invoice.AddLine(new InvoiceLine("Training course", 0.5m, 20.05m, LineCategory.Exempt));

        Assert.Equal(10.05m, invoice.Total);
    }
}

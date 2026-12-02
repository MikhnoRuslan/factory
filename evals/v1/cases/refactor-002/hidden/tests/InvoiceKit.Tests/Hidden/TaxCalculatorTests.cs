namespace InvoiceKit.Tests.Hidden;

public sealed class TaxCalculatorTests
{
    private static readonly InvoiceLine[] Mixed =
    [
        new("Keyboard", 2, 50m),
        new("Setup", 1, 120m, LineCategory.Services),
        new("Training course", 1, 200m, LineCategory.Exempt),
        new("Bread", 3, 12.40m, LineCategory.Food),
    ];

    [Fact]
    public void Exempt_lines_are_not_taxable() => Assert.Equal(257.20m, TaxCalculator.TaxableNet(Mixed));

    [Fact]
    public void Vat_is_the_standard_rate_on_the_taxable_net_rounded_to_the_rappen() =>
        Assert.Equal(20.83m, TaxCalculator.Vat(Mixed));

    [Fact]
    public void No_lines_no_vat()
    {
        Assert.Equal(0m, TaxCalculator.TaxableNet([]));
        Assert.Equal(0m, TaxCalculator.Vat([]));
    }

    [Fact]
    public void The_invoice_keeps_its_amounts()
    {
        var invoice = new Invoice("Acme Trading AG", new DateOnly(2026, 3, 15));
        foreach (var line in Mixed)
        {
            invoice.AddLine(line);
        }

        Assert.Equal(TaxCalculator.Vat(invoice.Lines), invoice.Vat);
        Assert.Equal(20.83m, invoice.Vat);
        Assert.Equal(478.05m, invoice.Total);
    }
}

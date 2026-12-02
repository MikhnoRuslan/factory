namespace InvoiceKit.Tests.Hidden;

public sealed class ReducedVatTests
{
    private static readonly DateOnly March15 = new(2026, 3, 15);

    [Fact]
    public void Food_is_taxed_at_the_reduced_rate()
    {
        var invoice = new Invoice("Muster Bakery", March15);
        invoice.AddLine(new InvoiceLine("Bread", 100, 1m, LineCategory.Food));

        Assert.Equal(2.60m, invoice.Vat);
        Assert.Equal(102.60m, invoice.Total);
    }

    [Fact]
    public void The_summary_has_one_entry_per_rate_highest_first()
    {
        var invoice = new Invoice("Muster Bakery", March15);
        invoice.AddLine(new InvoiceLine("Bread", 3, 12.40m, LineCategory.Food));
        invoice.AddLine(new InvoiceLine("Keyboard", 2, 50m));
        invoice.AddLine(new InvoiceLine("Training course", 1, 80m, LineCategory.Exempt));
        invoice.AddLine(new InvoiceLine("Delivery", 1, 20m, LineCategory.Services));

        var summary = invoice.VatSummary;

        Assert.Equal(2, summary.Count);
        Assert.Equal(new VatSummaryLine(0.081m, 120m, 9.72m), summary[0]);
        Assert.Equal(new VatSummaryLine(0.026m, 37.20m, 0.97m), summary[1]);
        Assert.Equal(10.69m, invoice.Vat);
        Assert.Equal(237.20m, invoice.Net);
        Assert.Equal(247.90m, invoice.Total);
    }

    [Fact]
    public void Standard_lines_alone_keep_their_vat()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 2, 50m));
        invoice.AddLine(new InvoiceLine("Setup", 1, 120m, LineCategory.Services));

        Assert.Equal([new VatSummaryLine(0.081m, 220m, 17.82m)], invoice.VatSummary);
        Assert.Equal(17.82m, invoice.Vat);
    }

    [Fact]
    public void Exempt_lines_are_not_in_the_summary()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Training course", 1, 200m, LineCategory.Exempt));

        Assert.Empty(invoice.VatSummary);
        Assert.Equal(0m, invoice.Vat);
    }
}

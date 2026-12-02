namespace InvoiceKit.Tests.Hidden;

public sealed class DiscountTests
{
    private static readonly DateOnly March15 = new(2026, 3, 15);

    [Fact]
    public void A_percentage_reduces_the_net_before_vat()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 1, 100m));
        invoice.AddLine(new InvoiceLine("Training course", 1, 50m, LineCategory.Exempt));

        invoice.ApplyDiscount(10m);

        Assert.Equal(10m, invoice.DiscountPercent);
        Assert.Equal(150m, invoice.Net);
        Assert.Equal(15.00m, invoice.Discount);
        Assert.Equal(7.29m, invoice.Vat);
        Assert.Equal(142.30m, invoice.Total);
    }

    [Fact]
    public void Amounts_are_rounded_like_the_rest_of_the_invoice()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 1, 99.90m));

        invoice.ApplyDiscount(12.5m);

        Assert.Equal(12.49m, invoice.Discount);
        Assert.Equal(7.08m, invoice.Vat);
        Assert.Equal(94.50m, invoice.Total);
    }

    [Fact]
    public void Applying_again_replaces_the_discount()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 1, 100m));

        invoice.ApplyDiscount(10m);
        invoice.ApplyDiscount(5m);

        Assert.Equal(5m, invoice.DiscountPercent);
        Assert.Equal(5.00m, invoice.Discount);
    }

    [Fact]
    public void Without_a_discount_nothing_changes()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 1, 100m));

        Assert.Equal(0m, invoice.DiscountPercent);
        Assert.Equal(0m, invoice.Discount);
        Assert.Equal(108.10m, invoice.Total);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(100.5)]
    public void A_percentage_outside_0_to_100_is_refused(double percent)
    {
        var invoice = new Invoice("Acme Trading AG", March15);

        Assert.Throws<ArgumentOutOfRangeException>(() => invoice.ApplyDiscount((decimal)percent));
    }

    [Fact]
    public void An_issued_invoice_takes_no_discount()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 1, 100m));
        invoice.Issue(new InvoiceNumbers());

        Assert.Throws<InvalidOperationException>(() => invoice.ApplyDiscount(10m));
    }
}

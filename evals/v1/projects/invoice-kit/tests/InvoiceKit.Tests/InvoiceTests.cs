namespace InvoiceKit.Tests;

public sealed class InvoiceTests
{
    private static readonly DateOnly March15 = new(2026, 3, 15);

    [Fact]
    public void Vat_is_added_at_the_standard_rate_and_the_total_rounded_to_five_rappen()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 2, 50m));
        invoice.AddLine(new InvoiceLine("Setup", 1, 120m, LineCategory.Services));

        Assert.Equal(220m, invoice.Net);
        Assert.Equal(17.82m, invoice.Vat);
        Assert.Equal(237.80m, invoice.Total);
    }

    [Fact]
    public void Exempt_lines_carry_no_vat()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 1, 100m));
        invoice.AddLine(new InvoiceLine("Training course", 1, 200m, LineCategory.Exempt));

        Assert.Equal(8.10m, invoice.Vat);
        Assert.Equal(308.10m, invoice.Total);
    }

    [Fact]
    public void Issuing_gives_a_number_and_freezes_the_invoice()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 1, 100m));

        invoice.Issue(new InvoiceNumbers());

        Assert.Equal("2026-0001", invoice.Number);
        Assert.Equal(InvoiceStatus.Issued, invoice.Status);
        Assert.Throws<InvalidOperationException>(() => invoice.AddLine(new InvoiceLine("Mouse", 1, 30m)));
    }

    [Fact]
    public void An_empty_invoice_is_not_issued() =>
        Assert.Throws<InvalidOperationException>(() => new Invoice("Acme Trading AG", March15).Issue(new InvoiceNumbers()));

    [Fact]
    public void A_credit_note_cancels_the_invoice()
    {
        var invoice = new Invoice("Acme Trading AG", March15);
        invoice.AddLine(new InvoiceLine("Keyboard", 2, 50m));
        invoice.AddLine(new InvoiceLine("Setup", 1, 120m, LineCategory.Services));
        invoice.Issue(new InvoiceNumbers());

        var note = invoice.CreateCreditNote(new DateOnly(2026, 3, 20));

        Assert.Equal("2026-0001", note.Cancels);
        Assert.Equal(InvoiceStatus.Draft, note.Status);
        Assert.Equal(-237.80m, note.Total);
    }
}

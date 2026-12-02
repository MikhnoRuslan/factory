namespace InvoiceKit.Tests;

public sealed class InvoiceStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "invoice-kit-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_pdf_is_saved_under_the_invoice_number()
    {
        var store = new InvoiceStore(_folder);
        var invoice = new Invoice("Acme Trading AG", new DateOnly(2026, 3, 15));
        invoice.AddLine(new InvoiceLine("Keyboard", 1, 100m));
        invoice.Issue(new InvoiceNumbers());

        var name = store.Save(invoice, [1, 2, 3]);

        Assert.Equal("2026-0001.pdf", name);
        Assert.Equal(["2026-0001.pdf"], store.List());
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(store.Folder, name)));
    }

    [Fact]
    public void A_draft_has_no_pdf() =>
        Assert.Throws<InvalidOperationException>(() => new InvoiceStore(_folder).Save(new Invoice("Acme Trading AG", new DateOnly(2026, 3, 15)), [1]));
}

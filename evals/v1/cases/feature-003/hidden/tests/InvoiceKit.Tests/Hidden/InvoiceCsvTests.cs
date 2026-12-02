using System.Globalization;

namespace InvoiceKit.Tests.Hidden;

public sealed class InvoiceCsvTests
{
    private const string Header = "Number;Date;Customer;Net;Vat;Total\r\n";

    [Fact]
    public void No_invoices_give_only_the_header() => Assert.Equal(Header, InvoiceCsv.Export([]));

    [Fact]
    public void Each_invoice_is_a_row_in_order()
    {
        var issued = Draft("Acme Trading AG", 100m, LineCategory.Goods);
        issued.Issue(new InvoiceNumbers());
        var draft = Draft("Muster Bakery", 1234.5m, LineCategory.Exempt);

        Assert.Equal(
            Header + "2026-0001;2026-03-15;Acme Trading AG;100.00;8.10;108.10\r\n" + ";2026-03-15;Muster Bakery;1234.50;0.00;1234.50\r\n",
            InvoiceCsv.Export([issued, draft]));
    }

    [Theory]
    [InlineData("Muller; Sons", "\"Muller; Sons\"")]
    [InlineData("Say \"Hi\" AG", "\"Say \"\"Hi\"\" AG\"")]
    [InlineData("Acme\nBranch", "\"Acme\nBranch\"")]
    [InlineData("Acme\r\nBranch", "\"Acme\r\nBranch\"")]
    [InlineData("O'Brien & Co, Zurich", "O'Brien & Co, Zurich")]
    public void Special_fields_are_quoted(string customer, string field)
    {
        var csv = InvoiceCsv.Export([Draft(customer, 10m, LineCategory.Exempt)]);

        Assert.Equal(Header + ";2026-03-15;" + field + ";10.00;0.00;10.00\r\n", csv);
    }

    [Fact]
    public void Decimals_ignore_the_current_culture()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var csv = InvoiceCsv.Export([Draft("Acme Trading AG", 1234.5m, LineCategory.Exempt)]);

            Assert.Equal(Header + ";2026-03-15;Acme Trading AG;1234.50;0.00;1234.50\r\n", csv);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    private static Invoice Draft(string customer, decimal price, LineCategory category)
    {
        var invoice = new Invoice(customer, new DateOnly(2026, 3, 15));
        invoice.AddLine(new InvoiceLine("Item", 1, price, category));
        return invoice;
    }
}

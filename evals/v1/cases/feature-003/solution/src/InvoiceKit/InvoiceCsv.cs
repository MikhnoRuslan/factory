using System.Globalization;
using System.Text;

namespace InvoiceKit;

/// <summary>Invoices as semicolon-separated CSV for accounting.</summary>
public static class InvoiceCsv
{
    private static readonly char[] Special = [';', '"', '\r', '\n'];

    public static string Export(IEnumerable<Invoice> invoices)
    {
        ArgumentNullException.ThrowIfNull(invoices);
        var csv = new StringBuilder("Number;Date;Customer;Net;Vat;Total\r\n");
        foreach (var invoice in invoices)
        {
            string[] fields =
            [
                invoice.Number ?? "",
                invoice.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                invoice.Customer,
                Amount(invoice.Net),
                Amount(invoice.Vat),
                Amount(invoice.Total),
            ];
            csv.Append(string.Join(';', fields.Select(Field))).Append("\r\n");
        }

        return csv.ToString();
    }

    private static string Amount(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Field(string value) =>
        value.IndexOfAny(Special) < 0 ? value : "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}

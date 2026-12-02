namespace InvoiceKit;

/// <summary>The VAT of a set of lines: the standard rate on the taxable lines, rounded to the Rappen.</summary>
public static class TaxCalculator
{
    /// <summary>The net of the lines that carry VAT; exempt lines are left out.</summary>
    public static decimal TaxableNet(IEnumerable<InvoiceLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return lines.Where(l => l.Category != LineCategory.Exempt).Sum(l => l.Net);
    }

    /// <summary>The VAT of the lines, rounded to the Rappen.</summary>
    public static decimal Vat(IEnumerable<InvoiceLine> lines) =>
        VatCalculator.VatOf(TaxableNet(lines), VatCalculator.StandardRate);
}

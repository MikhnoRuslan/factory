namespace InvoiceKit;

/// <summary>What a line sells. Exempt lines (training courses, medical services) carry no VAT.</summary>
public enum LineCategory
{
    Goods,
    Services,
    Food,
    Exempt,
}

/// <summary>One line of an invoice: a quantity (pieces or hours) at a unit price in CHF.</summary>
public sealed record InvoiceLine(string Description, decimal Quantity, decimal UnitPrice, LineCategory Category = LineCategory.Goods)
{
    /// <summary>Quantity times unit price, not rounded.</summary>
    public decimal Net => Quantity * UnitPrice;
}

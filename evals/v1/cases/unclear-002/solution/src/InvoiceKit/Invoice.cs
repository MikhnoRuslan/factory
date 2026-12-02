namespace InvoiceKit;

public enum InvoiceStatus
{
    Draft,
    Issued,
}

/// <summary>
/// An invoice in Swiss francs. Lines are added while it is a draft. Once issued, an invoice is immutable: its lines,
/// amounts and number never change again, and a mistake is corrected with a credit note
/// (<see cref="CreateCreditNote"/>) and a new invoice. The accounting audit relies on this.
/// </summary>
public sealed class Invoice
{
    private readonly List<InvoiceLine> _lines = [];

    public Invoice(string customer, DateOnly date)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(customer);
        Customer = customer;
        Date = date;
    }

    public string Customer { get; }

    public DateOnly Date { get; }

    /// <summary>The invoice number, given when the invoice is issued.</summary>
    public string? Number { get; private set; }

    public InvoiceStatus Status { get; private set; }

    /// <summary>For a credit note: the number of the invoice it cancels.</summary>
    public string? Cancels { get; private init; }

    public IReadOnlyList<InvoiceLine> Lines => _lines;

    /// <summary>The sum of the lines' net amounts.</summary>
    public decimal Net => _lines.Sum(l => l.Net);

    /// <summary>The discount on the whole invoice, in percent (0 to 100).</summary>
    public decimal DiscountPercent { get; private set; }

    /// <summary>The discount amount: the net times the percentage, rounded to the Rappen.</summary>
    public decimal Discount => Money.RoundToRappen(Net * DiscountPercent / 100m);

    /// <summary>
    /// VAT at the standard rate on the taxable lines less the discount, rounded to the Rappen; exempt lines carry none.
    /// </summary>
    public decimal Vat => VatCalculator.VatOf(TaxableNet * (1m - DiscountPercent / 100m), VatCalculator.StandardRate);

    /// <summary>Net less discount plus VAT, rounded to 5 Rappen.</summary>
    public decimal Total => Money.RoundToFiveRappen(Net - Discount + Vat);

    private decimal TaxableNet => _lines.Where(l => l.Category != LineCategory.Exempt).Sum(l => l.Net);

    public void AddLine(InvoiceLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        EnsureDraft();
        _lines.Add(line);
    }

    /// <summary>Sets the discount of a draft, before VAT; a new one replaces the old.</summary>
    public void ApplyDiscount(decimal percent)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(percent);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, 100m);
        EnsureDraft();
        DiscountPercent = percent;
    }

    /// <summary>Gives the invoice its number; from now on it cannot change.</summary>
    public void Issue(InvoiceNumbers numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        EnsureDraft();
        if (_lines.Count == 0)
        {
            throw new InvalidOperationException("An invoice without lines cannot be issued.");
        }

        Number = numbers.Next(Date);
        Status = InvoiceStatus.Issued;
    }

    /// <summary>A draft that cancels this issued invoice: the same lines with negative quantities.</summary>
    public Invoice CreateCreditNote(DateOnly date)
    {
        if (Status != InvoiceStatus.Issued)
        {
            throw new InvalidOperationException("Only an issued invoice can be credited.");
        }

        var note = new Invoice(Customer, date) { Cancels = Number };
        foreach (var line in _lines)
        {
            note._lines.Add(line with { Quantity = -line.Quantity });
        }

        return note;
    }

    private void EnsureDraft()
    {
        if (Status != InvoiceStatus.Draft)
        {
            throw new InvalidOperationException($"Invoice {Number} is issued and cannot change.");
        }
    }
}

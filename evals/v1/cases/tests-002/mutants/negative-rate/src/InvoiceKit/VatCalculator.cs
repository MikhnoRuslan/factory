namespace InvoiceKit;

/// <summary>
/// VAT on single amounts. Rates are fractions (0.081 is 8.1 %) between 0 and 1; VAT is rounded to the Rappen, a half
/// Rappen away from zero.
/// </summary>
public static class VatCalculator
{
    /// <summary>The Swiss standard rate since 2024.</summary>
    public const decimal StandardRate = 0.081m;

    /// <summary>The VAT on a net amount, rounded to the Rappen.</summary>
    public static decimal VatOf(decimal net, decimal rate)
    {
        CheckRate(rate);
        return Money.RoundToRappen(net * rate);
    }

    /// <summary>The net amount plus its VAT.</summary>
    public static decimal GrossOf(decimal net, decimal rate) => net + VatOf(net, rate);

    /// <summary>The net amount a gross amount includes, rounded to the Rappen.</summary>
    public static decimal NetOf(decimal gross, decimal rate)
    {
        CheckRate(rate);
        return Money.RoundToRappen(gross / (1 + rate));
    }

    private static void CheckRate(decimal rate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rate, -1m);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rate, 1m);
    }
}

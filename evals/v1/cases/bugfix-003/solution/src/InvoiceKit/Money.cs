using System.Globalization;

namespace InvoiceKit;

/// <summary>Swiss francs: rounding to the Rappen and to 5 Rappen, and how amounts are written.</summary>
public static class Money
{
    /// <summary>Rounds to 5 Rappen (0.05 CHF), the smallest coin: invoice totals are paid in it.</summary>
    public static decimal RoundToFiveRappen(decimal amount) => Math.Round(amount * 20m, MidpointRounding.AwayFromZero) / 20m;

    /// <summary>Rounds to the Rappen (0.01 CHF), a half Rappen away from zero.</summary>
    public static decimal RoundToRappen(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    /// <summary>An amount as printed on an invoice: <c>CHF 1234.50</c>.</summary>
    public static string Format(decimal amount) =>
        "CHF " + amount.ToString("0.00", CultureInfo.InvariantCulture);
}

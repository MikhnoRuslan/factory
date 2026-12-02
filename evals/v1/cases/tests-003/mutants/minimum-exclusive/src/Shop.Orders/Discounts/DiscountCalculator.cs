namespace Shop.Orders.Discounts;

/// <summary>How much a discount code takes off a subtotal.</summary>
public static class DiscountCalculator
{
    /// <summary>
    /// The discount in CHF: nothing when the subtotal is below the code's minimum subtotal (a subtotal equal to the
    /// minimum qualifies); otherwise the code's percentage of the subtotal, at most the code's maximum discount,
    /// rounded to the nearest 0.05 CHF (Swiss cash rounding, halves away from zero), and never more than the subtotal.
    /// A negative subtotal throws <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    public static decimal DiscountFor(decimal subtotal, DiscountCode code)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentOutOfRangeException.ThrowIfNegative(subtotal);
        if (subtotal <= code.MinimumSubtotal)
        {
            return 0m;
        }

        var discount = subtotal * code.Percent / 100m;
        if (code.MaximumDiscount is { } maximum && discount > maximum)
        {
            discount = maximum;
        }

        discount = Math.Round(discount * 20m, MidpointRounding.AwayFromZero) / 20m;
        return Math.Min(discount, subtotal);
    }
}

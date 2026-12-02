namespace Shop.Orders.Discounts;

/// <summary>
/// A discount code: a percentage off the subtotal, only from a minimum subtotal on and at most a maximum discount
/// (both in CHF, both optional).
/// </summary>
public sealed record DiscountCode(string Code, decimal Percent, decimal MinimumSubtotal = 0m, decimal? MaximumDiscount = null)
{
    /// <summary>The last day (UTC) the code can be used; null: it never expires.</summary>
    public DateOnly? ExpiresOn { get; init; }
}

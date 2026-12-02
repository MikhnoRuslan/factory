namespace Shop.Orders.Discounts;

/// <summary>The discount codes customers can use; codes are matched without regard to case.</summary>
public sealed class DiscountCatalog(IEnumerable<DiscountCode> codes)
{
    private readonly Dictionary<string, DiscountCode> _codes = codes.ToDictionary(code => code.Code, StringComparer.OrdinalIgnoreCase);

    /// <summary>The codes of the running campaigns.</summary>
    public static IReadOnlyList<DiscountCode> Defaults { get; } =
    [
        new("WELCOME10", 10m),
        new("BIGBASKET", 15m, MinimumSubtotal: 200m, MaximumDiscount: 50m),
    ];

    public DiscountCode? Find(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return _codes.GetValueOrDefault(code.Trim());
    }
}

/// <summary>A discount code that cannot be used; <see cref="Error"/> is the code the API answers with.</summary>
public sealed class DiscountCodeException(string error, string message) : Exception(message)
{
    public string Error { get; } = error;
}

namespace Shop.Orders;

/// <summary>One article of an order: the quantity times the unit price, in CHF.</summary>
public sealed record OrderLine(string Sku, int Quantity, decimal UnitPrice)
{
    public decimal Amount => Quantity * UnitPrice;
}

/// <summary>
/// A customer order, money in CHF. Its life: New → Paid → Shipped; a New or Paid order can be cancelled, a shipped
/// order cannot. A transition that is not allowed throws <see cref="InvalidOperationException"/>.
/// </summary>
public sealed class Order
{
    public Order(string customerEmail, IEnumerable<OrderLine> lines, DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(customerEmail);
        ArgumentNullException.ThrowIfNull(lines);
        CustomerEmail = customerEmail;
        Lines = [.. lines];
        if (Lines.Count == 0)
        {
            throw new ArgumentException("An order needs at least one line.", nameof(lines));
        }

        CreatedAt = createdAt;
    }

    public int Id { get; internal set; }

    public string CustomerEmail { get; }

    public DateTimeOffset CreatedAt { get; }

    public IReadOnlyList<OrderLine> Lines { get; }

    /// <summary>The customer's note for the warehouse, at most 500 characters.</summary>
    public string? Notes { get; init; }

    public string? DiscountCode { get; private set; }

    public decimal Discount { get; private set; }

    public decimal Subtotal => Lines.Sum(line => line.Amount);

    public decimal Total => Subtotal - Discount;

    public bool IsPaid { get; private set; }

    public bool IsShipped { get; private set; }

    public bool IsCancelled { get; private set; }

    /// <summary>The state for people and the API: New, Paid, Shipped or Cancelled.</summary>
    public string Status => IsCancelled ? "Cancelled" : IsShipped ? "Shipped" : IsPaid ? "Paid" : "New";

    public void MarkPaid()
    {
        if (IsPaid || IsCancelled)
        {
            throw Refused("paid");
        }

        IsPaid = true;
    }

    public void MarkShipped()
    {
        if (!IsPaid || IsShipped || IsCancelled)
        {
            throw Refused("shipped");
        }

        IsShipped = true;
    }

    public void Cancel()
    {
        if (IsCancelled)
        {
            throw Refused("cancelled");
        }

        IsCancelled = true;
    }

    internal void ApplyDiscount(string code, decimal amount)
    {
        DiscountCode = code;
        Discount = amount;
    }

    private InvalidOperationException Refused(string action) => new($"Order {Id} is {Status} and cannot be {action}.");
}

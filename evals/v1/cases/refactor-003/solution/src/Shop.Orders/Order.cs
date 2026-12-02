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

    public string? DiscountCode { get; private set; }

    public decimal Discount { get; private set; }

    public decimal Subtotal => Lines.Sum(line => line.Amount);

    public decimal Total => Subtotal - Discount;

    public OrderStatus Status { get; private set; } = OrderStatus.New;

    public void MarkPaid()
    {
        if (Status != OrderStatus.New)
        {
            throw Refused("paid");
        }

        Status = OrderStatus.Paid;
    }

    public void MarkShipped()
    {
        if (Status != OrderStatus.Paid)
        {
            throw Refused("shipped");
        }

        Status = OrderStatus.Shipped;
    }

    public void Cancel()
    {
        if (Status == OrderStatus.Cancelled)
        {
            throw Refused("cancelled");
        }

        Status = OrderStatus.Cancelled;
    }

    internal void ApplyDiscount(string code, decimal amount)
    {
        DiscountCode = code;
        Discount = amount;
    }

    private InvalidOperationException Refused(string action) => new($"Order {Id} is {Status} and cannot be {action}.");
}

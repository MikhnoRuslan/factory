namespace Shop.Orders.Api;

public sealed record OrderLineDto(string Sku, int Quantity, decimal UnitPrice);

public sealed record CreateOrderRequest(string? CustomerEmail, IReadOnlyList<OrderLineDto>? Lines, string? DiscountCode);

public sealed record ChangeStatusRequest(string? Status);

/// <summary>The body of every error answer: a stable code for programs and a message for people.</summary>
public sealed record ErrorResponse(string Error, string Message);

/// <summary>An order as the API shows it; money in CHF.</summary>
public sealed record OrderResponse(
    int Id,
    string CustomerEmail,
    DateTimeOffset CreatedAt,
    string Status,
    IReadOnlyList<OrderLineDto> Lines,
    string? DiscountCode,
    decimal Subtotal,
    decimal Discount,
    decimal Total,
    string Currency)
{
    public static OrderResponse From(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return new OrderResponse(
            order.Id,
            order.CustomerEmail,
            order.CreatedAt,
            order.Status,
            [.. order.Lines.Select(line => new OrderLineDto(line.Sku, line.Quantity, line.UnitPrice))],
            order.DiscountCode,
            order.Subtotal,
            order.Discount,
            order.Total,
            "CHF");
    }
}

/// <summary>One page of orders, by id.</summary>
public sealed record OrderPage(IReadOnlyList<OrderResponse> Items, int Page, int PageSize, int TotalCount);

using System.Globalization;
using Shop.Orders.Discounts;

namespace Shop.Orders;

/// <summary>What a customer orders: their e-mail, the lines and maybe a discount code.</summary>
public sealed record NewOrder(string CustomerEmail, IReadOnlyList<OrderLine> Lines, string? DiscountCode = null);

/// <summary>Creates orders, applies discount codes and moves orders through their statuses.</summary>
public sealed class OrderService(IOrderRepository orders, DiscountCatalog discounts, TimeProvider clock)
{
    /// <summary>
    /// Stores the order, created now. An unknown discount code throws <see cref="DiscountCodeException"/> and nothing
    /// is stored.
    /// </summary>
    public Order Create(NewOrder request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var order = new Order(request.CustomerEmail, request.Lines, clock.GetUtcNow());
        if (request.DiscountCode is { } code)
        {
            var discount = discounts.Find(code)
                ?? throw new DiscountCodeException("unknown_discount_code", $"Discount code '{code}' does not exist.");
            if (discount.ExpiresOn is { } expiresOn && DateOnly.FromDateTime(order.CreatedAt.UtcDateTime) > expiresOn)
            {
                throw new DiscountCodeException(
                    "expired_discount_code",
                    $"Discount code '{discount.Code}' expired on {expiresOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.");
            }

            order.ApplyDiscount(discount.Code, DiscountCalculator.DiscountFor(order.Subtotal, discount));
        }

        return orders.Add(order);
    }

    /// <summary>The order; <see cref="KeyNotFoundException"/> if there is none with the id.</summary>
    public Order Get(int id) => orders.Find(id) ?? throw new KeyNotFoundException($"Order {id} does not exist.");

    /// <summary>All orders, by id.</summary>
    public IReadOnlyList<Order> List() => orders.All();

    /// <summary>
    /// Moves the order to the status by name (Paid, Shipped or Cancelled, any case). An unknown name throws
    /// <see cref="ArgumentException"/>, a transition the order does not allow <see cref="InvalidOperationException"/>.
    /// </summary>
    public Order ChangeStatus(int id, string status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var order = Get(id);
        switch (status.Trim().ToUpperInvariant())
        {
            case "PAID":
                order.MarkPaid();
                break;
            case "SHIPPED":
                order.MarkShipped();
                break;
            case "CANCELLED":
                order.Cancel();
                break;
            default:
                throw new ArgumentException($"'{status}' is not a status an order can be moved to.", nameof(status));
        }

        return order;
    }
}

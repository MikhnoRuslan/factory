namespace Shop.Orders.Tests;

public sealed class OrderTests
{
    private static Order AnOrder() => new(
        "anna@example.test",
        [new OrderLine("MUG-01", 2, 14.90m), new OrderLine("TEA-07", 1, 8.50m)],
        new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Totals_add_up_the_lines()
    {
        var order = AnOrder();

        Assert.Equal(38.30m, order.Subtotal);
        Assert.Equal(38.30m, order.Total);
    }

    [Fact]
    public void An_order_goes_from_new_through_paid_to_shipped()
    {
        var order = AnOrder();
        Assert.Equal("New", order.Status);

        order.MarkPaid();
        order.MarkShipped();

        Assert.True(order.IsPaid);
        Assert.True(order.IsShipped);
        Assert.Equal("Shipped", order.Status);
    }

    [Fact]
    public void An_unpaid_order_cannot_ship() =>
        Assert.Throws<InvalidOperationException>(AnOrder().MarkShipped);

    [Fact]
    public void A_paid_order_can_be_cancelled()
    {
        var order = AnOrder();
        order.MarkPaid();

        order.Cancel();

        Assert.True(order.IsCancelled);
        Assert.Equal("Cancelled", order.Status);
    }

    [Fact]
    public void A_cancelled_order_cannot_be_paid()
    {
        var order = AnOrder();
        order.Cancel();

        Assert.Throws<InvalidOperationException>(order.MarkPaid);
    }
}

using Shop.Orders.Discounts;

namespace Shop.Orders.Tests;

public sealed class OrderServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    private static OrderService Service() =>
        new(new InMemoryOrderRepository(), new DiscountCatalog(DiscountCatalog.Defaults), new FixedClock(Now));

    private static NewOrder Basket(string? discountCode = null) => new(
        "anna@example.test",
        [new OrderLine("MUG-01", 2, 14.90m), new OrderLine("TEA-07", 1, 8.50m)],
        discountCode);

    [Fact]
    public void Created_orders_get_ids_and_the_current_time()
    {
        var service = Service();

        var first = service.Create(Basket());
        var second = service.Create(Basket());

        Assert.Equal(1, first.Id);
        Assert.Equal(2, second.Id);
        Assert.Equal(Now, second.CreatedAt);
        Assert.Same(second, service.Get(2));
    }

    [Fact]
    public void A_discount_code_lowers_the_total()
    {
        var order = Service().Create(Basket("welcome10"));

        Assert.Equal("WELCOME10", order.DiscountCode);
        Assert.Equal(3.85m, order.Discount);
        Assert.Equal(34.45m, order.Total);
    }

    [Fact]
    public void An_unknown_discount_code_is_refused_and_nothing_is_stored()
    {
        var service = Service();

        var error = Assert.Throws<DiscountCodeException>(() => service.Create(Basket("NOPE")));

        Assert.Equal("unknown_discount_code", error.Error);
        Assert.Empty(service.List());
    }

    [Fact]
    public void An_unknown_status_name_is_refused()
    {
        var service = Service();
        service.Create(Basket());

        Assert.Throws<ArgumentException>(() => service.ChangeStatus(1, "Lost"));
    }

    [Fact]
    public void An_unknown_order_is_not_found() =>
        Assert.Throws<KeyNotFoundException>(() => Service().Get(7));
}

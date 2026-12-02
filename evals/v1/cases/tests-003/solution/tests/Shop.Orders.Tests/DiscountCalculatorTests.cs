using Shop.Orders.Discounts;

namespace Shop.Orders.Tests;

public sealed class DiscountCalculatorTests
{
    private static readonly DiscountCode Big = new("BIGBASKET", 15m, MinimumSubtotal: 200m, MaximumDiscount: 50m);

    [Theory]
    [InlineData(100, 10, 10)]
    [InlineData(12.34, 10, 1.25)]
    [InlineData(38.30, 10, 3.85)]
    [InlineData(1.25, 10, 0.15)]
    [InlineData(0, 10, 0)]
    public void The_percentage_is_rounded_to_five_centimes(decimal subtotal, decimal percent, decimal discount) =>
        Assert.Equal(discount, DiscountCalculator.DiscountFor(subtotal, new DiscountCode("T", percent)));

    [Fact]
    public void Below_the_minimum_there_is_no_discount() =>
        Assert.Equal(0m, DiscountCalculator.DiscountFor(199.95m, Big));

    [Fact]
    public void A_subtotal_equal_to_the_minimum_qualifies() =>
        Assert.Equal(30m, DiscountCalculator.DiscountFor(200m, Big));

    [Fact]
    public void The_discount_stops_at_the_maximum() =>
        Assert.Equal(50m, DiscountCalculator.DiscountFor(400m, Big));

    [Fact]
    public void The_discount_is_never_more_than_the_subtotal() =>
        Assert.Equal(10m, DiscountCalculator.DiscountFor(10m, new DiscountCode("ALL", 150m)));

    [Fact]
    public void A_negative_subtotal_is_refused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscountCalculator.DiscountFor(-1m, new DiscountCode("T", 10m)));
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shop.Orders.Discounts;

namespace Shop.Orders.Tests.Hidden;

public sealed class DiscountExpiryTests
{
    private static readonly DiscountCode Spring = new("SPRING", 10m) { ExpiresOn = new DateOnly(2026, 3, 31) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OrderService Service(DateTimeOffset now, params DiscountCode[] codes) =>
        new(new InMemoryOrderRepository(), new DiscountCatalog(codes), new StoppedClock(now));

    private static NewOrder Basket(string code) => new("anna@example.test", [new OrderLine("MUG-01", 1, 100m)], code);

    [Fact]
    public void A_code_is_refused_the_day_after_it_expires()
    {
        var service = Service(new DateTimeOffset(2026, 4, 1, 0, 30, 0, TimeSpan.Zero), Spring);

        var error = Assert.Throws<DiscountCodeException>(() => service.Create(Basket("SPRING")));

        Assert.Equal("expired_discount_code", error.Error);
        Assert.Empty(service.List());
    }

    [Fact]
    public void A_code_works_through_its_last_day_in_utc()
    {
        var service = Service(new DateTimeOffset(2026, 3, 31, 23, 59, 0, TimeSpan.Zero), Spring);

        var order = service.Create(Basket("SPRING"));

        Assert.Equal(10m, order.Discount);
    }

    [Fact]
    public void The_utc_date_counts_not_the_local_one()
    {
        // 2026-04-01 01:30 in Zurich is still 2026-03-31 in UTC.
        var service = Service(new DateTimeOffset(2026, 4, 1, 1, 30, 0, TimeSpan.FromHours(2)), Spring);

        Assert.Equal(10m, service.Create(Basket("SPRING")).Discount);
    }

    [Fact]
    public void A_code_without_expiry_never_expires()
    {
        var service = Service(new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero), new DiscountCode("FOREVER", 5m));

        Assert.Equal(5m, service.Create(Basket("FOREVER")).Discount);
        Assert.Null(new DiscountCode("FOREVER", 5m).ExpiresOn);
    }

    [Fact]
    public async Task The_api_refuses_an_expired_code()
    {
        await using var app = new WebApplicationFactory<Program>();
        await using var factory = app.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
        {
            services.AddSingleton(new DiscountCatalog([Spring]));
            services.AddSingleton<TimeProvider>(new StoppedClock(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero)));
        }));
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/orders",
            new { customerEmail = "anna@example.test", lines = new[] { new { sku = "MUG-01", quantity = 1, unitPrice = 100m } }, discountCode = "SPRING" },
            Ct);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("expired_discount_code", error.GetProperty("error").GetString());
    }

    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("eval", now.Offset, "eval", "eval");
    }
}

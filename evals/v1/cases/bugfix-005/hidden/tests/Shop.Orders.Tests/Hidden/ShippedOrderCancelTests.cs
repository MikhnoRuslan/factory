using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Shop.Orders.Tests.Hidden;

public sealed class ShippedOrderCancelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Order AnOrder() =>
        new("anna@example.test", [new OrderLine("MUG-01", 1, 14.90m)], DateTimeOffset.UnixEpoch);

    [Fact]
    public void A_shipped_order_cannot_be_cancelled()
    {
        var order = AnOrder();
        order.MarkPaid();
        order.MarkShipped();

        Assert.Throws<InvalidOperationException>(order.Cancel);
        Assert.Equal("Shipped", order.Status);
    }

    [Fact]
    public void New_and_paid_orders_can_still_be_cancelled()
    {
        var fresh = AnOrder();
        var paid = AnOrder();
        paid.MarkPaid();

        fresh.Cancel();
        paid.Cancel();

        Assert.Equal("Cancelled", fresh.Status);
        Assert.Equal("Cancelled", paid.Status);
    }

    [Fact]
    public async Task The_api_refuses_to_cancel_a_shipped_order()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync(
            "/orders",
            new { customerEmail = "anna@example.test", lines = new[] { new { sku = "MUG-01", quantity = 1, unitPrice = 14.90m } } },
            Ct);
        var status = $"{created.Headers.Location}/status";
        using var paid = await client.PutAsJsonAsync(status, new { status = "Paid" }, Ct);
        using var shipped = await client.PutAsJsonAsync(status, new { status = "Shipped" }, Ct);

        using var cancelled = await client.PutAsJsonAsync(status, new { status = "Cancelled" }, Ct);
        var error = await cancelled.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var order = await client.GetFromJsonAsync<JsonElement>(created.Headers.Location, Ct);

        Assert.Equal(HttpStatusCode.OK, shipped.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, cancelled.StatusCode);
        Assert.Equal("invalid_transition", error.GetProperty("error").GetString());
        Assert.Equal("Shipped", order.GetProperty("status").GetString());
    }
}

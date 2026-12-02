using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Shop.Orders.Tests.Hidden;

public sealed class OrderStatusEnumTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Order AnOrder() =>
        new("anna@example.test", [new OrderLine("MUG-01", 1, 14.90m)], DateTimeOffset.UnixEpoch);

    [Fact]
    public void The_status_is_an_enum_of_four_states() =>
        Assert.Equal(["New", "Paid", "Shipped", "Cancelled"], Enum.GetNames<OrderStatus>());

    [Theory]
    [InlineData("IsPaid")]
    [InlineData("IsShipped")]
    [InlineData("IsCancelled")]
    public void The_flags_are_gone(string flag) =>
        Assert.Null(typeof(Order).GetProperty(flag));

    [Fact]
    public void The_status_follows_the_life_of_the_order()
    {
        var order = AnOrder();
        Assert.Equal(OrderStatus.New, order.Status);

        order.MarkPaid();
        Assert.Equal(OrderStatus.Paid, order.Status);

        order.MarkShipped();
        Assert.Equal(OrderStatus.Shipped, order.Status);

        var other = AnOrder();
        other.Cancel();
        Assert.Equal(OrderStatus.Cancelled, other.Status);
    }

    [Fact]
    public void Refused_transitions_stay_refused()
    {
        var fresh = AnOrder();
        var paid = AnOrder();
        paid.MarkPaid();
        var cancelled = AnOrder();
        cancelled.Cancel();

        Assert.Throws<InvalidOperationException>(fresh.MarkShipped);
        Assert.Throws<InvalidOperationException>(paid.MarkPaid);
        Assert.Throws<InvalidOperationException>(cancelled.MarkPaid);
        Assert.Throws<InvalidOperationException>(cancelled.MarkShipped);
        Assert.Throws<InvalidOperationException>(cancelled.Cancel);
        Assert.Equal(OrderStatus.Paid, paid.Status);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
    }

    [Fact]
    public async Task The_api_still_shows_the_status_as_a_string()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync(
            "/orders",
            new { customerEmail = "anna@example.test", lines = new[] { new { sku = "MUG-01", quantity = 1, unitPrice = 14.90m } } },
            Ct);

        using var paid = await client.PutAsJsonAsync($"{created.Headers.Location}/status", new { status = "Paid" }, Ct);
        var answer = await paid.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var order = await client.GetFromJsonAsync<JsonElement>(created.Headers.Location, Ct);

        Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
        Assert.Equal("Paid", answer.GetProperty("status").GetString());
        Assert.Equal("Paid", order.GetProperty("status").GetString());
    }
}

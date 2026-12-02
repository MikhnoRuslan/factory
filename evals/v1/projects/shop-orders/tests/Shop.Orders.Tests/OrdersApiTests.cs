using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Shop.Orders.Tests;

public sealed class OrdersApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Basket() => new
    {
        customerEmail = "anna@example.test",
        lines = new[] { new { sku = "MUG-01", quantity = 2, unitPrice = 14.90m } },
    };

    [Fact]
    public async Task A_created_order_can_be_read_back()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/orders", Basket(), Ct);
        var order = await client.GetFromJsonAsync<JsonElement>(created.Headers.Location, Ct);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("New", order.GetProperty("status").GetString());
        Assert.Equal(29.80m, order.GetProperty("total").GetDecimal());
        Assert.Equal("CHF", order.GetProperty("currency").GetString());
    }

    [Fact]
    public async Task An_order_without_lines_is_refused()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/orders", new { customerEmail = "anna@example.test", lines = Array.Empty<object>() }, Ct);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_order", error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task An_unpaid_order_cannot_ship()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/orders", Basket(), Ct);

        using var response = await client.PutAsJsonAsync($"{created.Headers.Location}/status", new { status = "Shipped" }, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }
}

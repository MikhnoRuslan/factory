using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Shop.Orders.Tests.Hidden;

public sealed class OrderNotFoundTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_unknown_order_is_not_found()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/orders/42", Ct);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("order_not_found", error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Existing_orders_are_still_found()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync(
            "/orders",
            new { customerEmail = "anna@example.test", lines = new[] { new { sku = "MUG-01", quantity = 1, unitPrice = 14.90m } } },
            Ct);

        using var found = await client.GetAsync("/orders/1", Ct);
        using var missing = await client.GetAsync("/orders/2", Ct);

        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}

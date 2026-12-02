using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Shop.Orders.Tests.Hidden;

public sealed class OrderNotesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Basket(string? notes) => new
    {
        customerEmail = "anna@example.test",
        lines = new[] { new { sku = "MUG-01", quantity = 1, unitPrice = 14.90m } },
        notes,
    };

    [Fact]
    public async Task Notes_are_kept_with_the_order()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/orders", Basket("Leave the parcel with the neighbour"), Ct);
        var answer = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var order = await client.GetFromJsonAsync<JsonElement>(created.Headers.Location, Ct);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("Leave the parcel with the neighbour", answer.GetProperty("notes").GetString());
        Assert.Equal("Leave the parcel with the neighbour", order.GetProperty("notes").GetString());
    }

    [Fact]
    public async Task Without_notes_the_field_is_null()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync(
            "/orders",
            new { customerEmail = "anna@example.test", lines = new[] { new { sku = "MUG-01", quantity = 1, unitPrice = 14.90m } } },
            Ct);
        var order = await client.GetFromJsonAsync<JsonElement>(created.Headers.Location, Ct);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(JsonValueKind.Null, order.GetProperty("notes").ValueKind);
    }

    [Fact]
    public async Task Five_hundred_characters_are_allowed_more_are_not()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        using var fits = await client.PostAsJsonAsync("/orders", Basket(new string('x', 500)), Ct);
        using var tooLong = await client.PostAsJsonAsync("/orders", Basket(new string('x', 501)), Ct);
        var error = await tooLong.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(HttpStatusCode.Created, fits.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal("invalid_order", error.GetProperty("error").GetString());
    }
}

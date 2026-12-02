using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Shop.Orders.Tests.Hidden;

public sealed class OrdersPagingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task CreateOrders(HttpClient client, int count)
    {
        for (var i = 0; i < count; i++)
        {
            using var response = await client.PostAsJsonAsync(
                "/orders",
                new { customerEmail = "buyer@example.test", lines = new[] { new { sku = "MUG-01", quantity = 1, unitPrice = 10m } } },
                Ct);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }
    }

    private static int[] Ids(JsonElement page) =>
        [.. page.GetProperty("items").EnumerateArray().Select(order => order.GetProperty("id").GetInt32())];

    [Fact]
    public async Task The_first_page_of_twenty_is_the_default()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        await CreateOrders(client, 25);

        var page = await client.GetFromJsonAsync<JsonElement>("/orders", Ct);

        Assert.Equal(Enumerable.Range(1, 20), Ids(page));
        Assert.Equal(1, page.GetProperty("page").GetInt32());
        Assert.Equal(20, page.GetProperty("pageSize").GetInt32());
        Assert.Equal(25, page.GetProperty("totalCount").GetInt32());
        Assert.Equal("buyer@example.test", page.GetProperty("items")[0].GetProperty("customerEmail").GetString());
    }

    [Fact]
    public async Task Pages_follow_the_ids()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        await CreateOrders(client, 25);

        var second = await client.GetFromJsonAsync<JsonElement>("/orders?page=2&pageSize=10", Ct);
        var last = await client.GetFromJsonAsync<JsonElement>("/orders?page=2", Ct);
        var past = await client.GetFromJsonAsync<JsonElement>("/orders?page=4&pageSize=10", Ct);

        Assert.Equal(Enumerable.Range(11, 10), Ids(second));
        Assert.Equal(2, second.GetProperty("page").GetInt32());
        Assert.Equal(10, second.GetProperty("pageSize").GetInt32());
        Assert.Equal(Enumerable.Range(21, 5), Ids(last));
        Assert.Empty(Ids(past));
        Assert.Equal(25, past.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task No_orders_give_an_empty_page()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        var page = await client.GetFromJsonAsync<JsonElement>("/orders", Ct);

        Assert.Empty(Ids(page));
        Assert.Equal(0, page.GetProperty("totalCount").GetInt32());
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("page=-1")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    public async Task Paging_out_of_range_is_refused(string query)
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/orders?{query}", Ct);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_paging", error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_page_of_one_hundred_is_allowed()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        await CreateOrders(client, 3);

        var page = await client.GetFromJsonAsync<JsonElement>("/orders?pageSize=100", Ct);

        Assert.Equal([1, 2, 3], Ids(page));
    }
}

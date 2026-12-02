using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Shop.Orders.Tests.Hidden;

public sealed class OrdersCsvExportTests
{
    private const string Header = "id,created_at,customer_email,status,subtotal,discount,total,currency";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplicationFactory<Program> At(WebApplicationFactory<Program> app, DateTimeOffset now) =>
        app.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.AddSingleton<TimeProvider>(new StoppedClock(now))));

    private static string[] Lines(string body)
    {
        Assert.DoesNotContain("\r", body, StringComparison.Ordinal);
        Assert.EndsWith("\n", body, StringComparison.Ordinal);
        return body[..^1].Split('\n');
    }

    [Fact]
    public async Task Orders_are_exported_as_csv()
    {
        await using var app = new WebApplicationFactory<Program>();
        await using var factory = At(app, new DateTimeOffset(2026, 11, 2, 10, 5, 0, TimeSpan.FromHours(1)));
        using var client = factory.CreateClient();
        using var first = await client.PostAsJsonAsync(
            "/orders",
            new { customerEmail = "anna@example.test", lines = new[] { new { sku = "MUG-01", quantity = 2, unitPrice = 14.90m } }, discountCode = "WELCOME10" },
            Ct);
        using var second = await client.PostAsJsonAsync(
            "/orders",
            new { customerEmail = "smith,b@example.test", lines = new[] { new { sku = "SOFA-3", quantity = 1, unitPrice = 1234.5m } } },
            Ct);
        using var paid = await client.PutAsJsonAsync("/orders/2/status", new { status = "Paid" }, Ct);

        using var response = await client.GetAsync("/orders/export", Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        var disposition = response.Content.Headers.ContentDisposition;
        Assert.Equal("attachment", disposition?.DispositionType);
        Assert.Equal("orders.csv", (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"'));
        Assert.Equal(
            [
                Header,
                "1,2026-11-02T09:05:00Z,anna@example.test,New,29.80,3.00,26.80,CHF",
                "2,2026-11-02T09:05:00Z,\"smith,b@example.test\",Paid,1234.50,0.00,1234.50,CHF",
            ],
            Lines(body));
    }

    [Fact]
    public async Task Without_orders_only_the_header_is_exported()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/orders/export", Ct);

        Assert.Equal([Header], Lines(await response.Content.ReadAsStringAsync(Ct)));
    }

    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }
}

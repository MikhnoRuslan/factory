using Shop.Orders;
using Shop.Orders.Api;
using Shop.Orders.Discounts;
using Shop.Orders.Payments;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IOrderRepository, InMemoryOrderRepository>();
builder.Services.AddSingleton(new DiscountCatalog(DiscountCatalog.Defaults));
builder.Services.AddSingleton<OrderService>();
builder.Services.AddSingleton(RetryPolicy.Default);
builder.Services.AddHttpClient<PaymentGatewayClient>(http =>
    http.BaseAddress = new Uri(builder.Configuration["Payments:BaseUrl"] ?? "https://payments.invalid/"));

var app = builder.Build();
app.MapOrderEndpoints();
app.Run();

/// <summary>The entry point; public so the API tests can start the app.</summary>
public partial class Program
{
}

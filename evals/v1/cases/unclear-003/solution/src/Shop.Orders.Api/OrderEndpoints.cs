using System.Globalization;
using System.Text;
using Shop.Orders.Discounts;
using Shop.Orders.Payments;

namespace Shop.Orders.Api;

/// <summary>The HTTP API of the orders, under <c>/orders</c>.</summary>
public static class OrderEndpoints
{
    public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var orders = app.MapGroup("/orders");
        orders.MapGet("/", ListOrders);
        orders.MapGet("/{id:int}", GetById);
        orders.MapGet("/export", Export);
        orders.MapPost("/", Create);
        orders.MapPut("/{id:int}/status", ChangeStatus);
        orders.MapPost("/{id:int}/pay", PayAsync);
    }

    private static IResult ListOrders(OrderService service) =>
        Results.Ok(service.List().Select(OrderResponse.From).ToList());

    private static IResult GetById(int id, OrderService service) =>
        Results.Ok(OrderResponse.From(service.Get(id)));

    /// <summary>All orders as CSV for the monthly bookkeeping, by id.</summary>
    private static IResult Export(OrderService service)
    {
        var csv = new StringBuilder("id,created_at,customer_email,status,subtotal,discount,total,currency\n");
        foreach (var order in service.List())
        {
            csv.Append(CultureInfo.InvariantCulture, $"{order.Id},{order.CreatedAt.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'},")
                .Append(Field(order.CustomerEmail))
                .Append(CultureInfo.InvariantCulture, $",{order.Status},{order.Subtotal:0.00},{order.Discount:0.00},{order.Total:0.00},CHF\n");
        }

        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv", "orders.csv");
    }

    /// <summary>The value as a CSV field: quoted when it holds a comma or a quote (RFC 4180).</summary>
    private static string Field(string value) =>
        value.Contains(',', StringComparison.Ordinal) || value.Contains('"', StringComparison.Ordinal)
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;

    private static IResult Create(CreateOrderRequest request, OrderService service)
    {
        if (string.IsNullOrWhiteSpace(request.CustomerEmail) || !request.CustomerEmail.Contains('@', StringComparison.Ordinal))
        {
            return Invalid("customerEmail must be an e-mail address.");
        }

        if (request.Lines is not { Count: > 0 })
        {
            return Invalid("An order needs at least one line.");
        }

        if (request.Lines.Any(line => string.IsNullOrWhiteSpace(line.Sku) || line.Quantity < 1 || line.UnitPrice < 0))
        {
            return Invalid("Every line needs a SKU, a quantity of at least 1 and a unit price of at least 0.");
        }

        try
        {
            var order = service.Create(new NewOrder(
                request.CustomerEmail,
                [.. request.Lines.Select(line => new OrderLine(line.Sku, line.Quantity, line.UnitPrice))],
                string.IsNullOrWhiteSpace(request.DiscountCode) ? null : request.DiscountCode));
            return Results.Created($"/orders/{order.Id}", OrderResponse.From(order));
        }
        catch (DiscountCodeException e)
        {
            return Results.BadRequest(new ErrorResponse(e.Error, e.Message));
        }
    }

    private static IResult ChangeStatus(int id, ChangeStatusRequest request, OrderService service)
    {
        try
        {
            return Results.Ok(OrderResponse.From(service.ChangeStatus(id, request.Status ?? "")));
        }
        catch (KeyNotFoundException e)
        {
            return Results.NotFound(new ErrorResponse("order_not_found", e.Message));
        }
        catch (ArgumentException e)
        {
            return Results.BadRequest(new ErrorResponse("unknown_status", e.Message));
        }
        catch (InvalidOperationException e)
        {
            return Results.Conflict(new ErrorResponse("invalid_transition", e.Message));
        }
    }

    private static async Task<IResult> PayAsync(
        int id, OrderService service, PaymentGatewayClient payments, CancellationToken cancellationToken)
    {
        Order order;
        try
        {
            order = service.Get(id);
        }
        catch (KeyNotFoundException e)
        {
            return Results.NotFound(new ErrorResponse("order_not_found", e.Message));
        }

        if (order.IsPaid || order.IsCancelled)
        {
            return Results.Conflict(new ErrorResponse("invalid_transition", $"Order {id} is {order.Status} and cannot be paid."));
        }

        var result = await payments.ChargeAsync(order, cancellationToken);
        if (!result.Succeeded)
        {
            return Results.Json(new ErrorResponse("payment_failed", result.Error ?? "declined"), statusCode: StatusCodes.Status402PaymentRequired);
        }

        order.MarkPaid();
        return Results.Ok(OrderResponse.From(order));
    }

    private static IResult Invalid(string message) => Results.BadRequest(new ErrorResponse("invalid_order", message));
}

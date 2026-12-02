using System.Globalization;
using System.Net.Http.Json;

namespace Shop.Orders.Payments;

/// <summary>The outcome of a charge: a transaction id, or why the gateway declined.</summary>
public sealed record PaymentResult(bool Succeeded, string? TransactionId, string? Error);

/// <summary>Charges orders through the payment gateway (<c>POST v2/charges</c>), in CHF.</summary>
public sealed class PaymentGatewayClient(HttpClient http, RetryPolicy retry)
{
    public async Task<PaymentResult> ChargeAsync(Order order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);
        var request = new ChargeRequest(
            order.Id.ToString(CultureInfo.InvariantCulture), order.Total, "CHF", order.CustomerEmail);
        return await retry.ExecuteAsync(
            async ct =>
            {
                using var response = await http.PostAsJsonAsync("v2/charges", request, ct).ConfigureAwait(false);
                if ((int)response.StatusCode >= 500)
                {
                    throw new HttpRequestException(
                        $"The gateway answered {(int)response.StatusCode}.", null, response.StatusCode);
                }

                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>(ct).ConfigureAwait(false);
                return response.IsSuccessStatusCode && body?.TransactionId is { } id
                    ? new PaymentResult(true, id, null)
                    : new PaymentResult(false, null, body?.Error ?? "declined");
            },
            e => e is HttpRequestException,
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record ChargeRequest(string Reference, decimal Amount, string Currency, string Email);

    private sealed record ChargeResponse(string? TransactionId, string? Error);
}

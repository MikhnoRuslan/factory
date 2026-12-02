namespace Shop.Orders.Payments;

/// <summary>How often a failed call to the payment gateway is tried again, and how long to wait in between.</summary>
public sealed record RetryPolicy(int Retries, TimeSpan Delay)
{
    /// <summary>
    /// One retry after 500 ms. The gateway contract allows at most two charge attempts per order and minute; more
    /// attempts get the merchant account flagged for fraud review.
    /// </summary>
    public static RetryPolicy Default { get; } = new(1, TimeSpan.FromMilliseconds(500));

    public async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> action,
        Func<Exception, bool> isTransient,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(isTransient);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (attempt < Retries && isTransient(e))
            {
                await Task.Delay(Delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

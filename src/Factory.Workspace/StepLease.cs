using Factory.Data.Queue;

namespace Factory.Workspace;

/// <summary>
/// Keeps the lease of a claimed step while a worker runs it: a heartbeat three times per lease. When the lease is lost
/// (taken over, task cancelled), or cannot be confirmed before it would run out (the database is unreachable),
/// <paramref name="lost"/> is cancelled: another worker may take the step, and two workers must never work in one
/// worktree. Returns when <paramref name="lost"/> is cancelled, by this or by the caller.
/// </summary>
public static class StepLease
{
    public static async Task KeepAsync(StepBroker broker, ClaimedStep claim, string worker, TimeSpan lease, CancellationTokenSource lost)
    {
        var confirmed = DateTimeOffset.UtcNow;
        try
        {
            while (true)
            {
                await Task.Delay(lease / 3, lost.Token);

                // A heartbeat that hangs must not outlive the lease: it may take until the lease is two-thirds gone.
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lost.Token);
                attempt.CancelAfter(Remaining(confirmed, lease));
                try
                {
                    if (!await broker.HeartbeatAsync(claim, worker, attempt.Token))
                    {
                        await lost.CancelAsync();
                        return;
                    }

                    confirmed = DateTimeOffset.UtcNow;
                }
                catch (Exception e) when (!lost.IsCancellationRequested
                    && e is Npgsql.NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
                {
                    if (DateTimeOffset.UtcNow - confirmed >= lease * 2 / 3)
                    {
                        await lost.CancelAsync();
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static TimeSpan Remaining(DateTimeOffset confirmed, TimeSpan lease)
    {
        var left = confirmed + (lease * 2 / 3) - DateTimeOffset.UtcNow;
        return left > TimeSpan.FromMilliseconds(100) ? left : TimeSpan.FromMilliseconds(100);
    }
}

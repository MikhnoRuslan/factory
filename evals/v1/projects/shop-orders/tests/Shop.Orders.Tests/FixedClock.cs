namespace Shop.Orders.Tests;

/// <summary>A clock that always shows the same moment.</summary>
internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

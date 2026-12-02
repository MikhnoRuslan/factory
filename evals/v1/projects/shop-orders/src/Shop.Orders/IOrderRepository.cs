namespace Shop.Orders;

/// <summary>Where orders are kept.</summary>
public interface IOrderRepository
{
    /// <summary>Stores a new order and gives it the next id.</summary>
    Order Add(Order order);

    Order? Find(int id);

    /// <summary>All orders, by id.</summary>
    IReadOnlyList<Order> All();
}

/// <summary>Orders in memory, for the demo shop and the tests.</summary>
public sealed class InMemoryOrderRepository : IOrderRepository
{
    private readonly Lock _lock = new();
    private readonly List<Order> _orders = [];

    public Order Add(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        lock (_lock)
        {
            order.Id = _orders.Count + 1;
            _orders.Add(order);
            return order;
        }
    }

    public Order? Find(int id)
    {
        lock (_lock)
        {
            return _orders.Find(order => order.Id == id);
        }
    }

    public IReadOnlyList<Order> All()
    {
        lock (_lock)
        {
            return [.. _orders];
        }
    }
}

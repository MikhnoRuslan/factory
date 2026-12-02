namespace Shop.Orders;

/// <summary>Where an order is in its life.</summary>
public enum OrderStatus
{
    New,
    Paid,
    Shipped,
    Cancelled,
}

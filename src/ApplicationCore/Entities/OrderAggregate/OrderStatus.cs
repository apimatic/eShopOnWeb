namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Where an order is in its payment / fulfilment life cycle.</summary>
public enum OrderStatus
{
    /// <summary>Placed, no money held yet (also the value of every pre-existing order).</summary>
    AwaitingPayment = 0,
    /// <summary>The order total is held (authorized) on the shopper's card, nothing captured.</summary>
    Authorized = 1,
    /// <summary>Held funds were captured when an operator fulfilled the order.</summary>
    Fulfilled = 2,
    /// <summary>Cancelled before fulfilment; any hold was released.</summary>
    Cancelled = 3,
    /// <summary>Fulfilled and part of the captured amount was refunded.</summary>
    PartiallyRefunded = 4,
    /// <summary>Fulfilled and the whole captured amount was refunded.</summary>
    Refunded = 5
}

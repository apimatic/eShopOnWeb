namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Lifecycle of an order with respect to payment and fulfilment.</summary>
public enum OrderStatus
{
    /// <summary>Placed, no money held yet (also the state of every order created before payments existed).</summary>
    AwaitingPayment = 0,
    /// <summary>The order total is held on the shopper's card; nothing captured.</summary>
    Authorized = 1,
    /// <summary>Money captured.</summary>
    Fulfilled = 2,
    /// <summary>Cancelled before fulfilment; any hold was released.</summary>
    Cancelled = 3,
    /// <summary>Some of the captured amount was refunded.</summary>
    PartiallyRefunded = 4,
    /// <summary>The whole captured amount was refunded.</summary>
    Refunded = 5
}

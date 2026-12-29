namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Lifecycle of an order with respect to payment and fulfilment.</summary>
public enum OrderStatus
{
    /// <summary>Placed; no money held yet.</summary>
    AwaitingPayment = 0,
    /// <summary>The order total is held (authorized) on the shopper's card; nothing taken yet.</summary>
    Authorized = 1,
    /// <summary>Fulfilled: the held money has been captured.</summary>
    Fulfilled = 2,
    /// <summary>Cancelled before fulfilment; any hold has been released.</summary>
    Cancelled = 3
}

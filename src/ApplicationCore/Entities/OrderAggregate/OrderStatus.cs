namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Where an order is in the pay / fulfil / cancel life cycle.</summary>
public enum OrderStatus
{
    /// <summary>Placed, nothing held on the shopper's card yet.</summary>
    AwaitingPayment = 0,
    /// <summary>The order total is held (authorized) at the payment processor, not yet taken.</summary>
    Authorized = 1,
    /// <summary>Fulfilled: the held funds were captured.</summary>
    Fulfilled = 2,
    /// <summary>Cancelled before fulfilment; any hold was released.</summary>
    Cancelled = 3
}

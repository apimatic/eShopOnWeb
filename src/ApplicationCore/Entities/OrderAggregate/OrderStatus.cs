namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Payment/fulfilment lifecycle of an order.</summary>
public enum OrderStatus
{
    /// <summary>Placed, no funds held yet (also the state of every pre-existing order).</summary>
    AwaitingPayment = 0,
    /// <summary>A payment attempt is in flight (intent recorded before PayPal is called).</summary>
    PaymentPending = 1,
    /// <summary>Funds are held (authorized), not yet taken.</summary>
    Authorized = 2,
    /// <summary>Fulfilled; funds captured.</summary>
    Fulfilled = 3,
    /// <summary>Cancelled before fulfilment; hold released.</summary>
    Cancelled = 4,
    PartiallyRefunded = 5,
    Refunded = 6
}

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// Lifecycle of an order once money is involved. Refund progress is carried by the order's
/// <see cref="OrderPayment"/> (a fulfilled order stays <see cref="Fulfilled"/> while it is refunded).
/// </summary>
public enum OrderStatus
{
    /// <summary>Placed; no hold on the shopper's money yet.</summary>
    AwaitingPayment = 0,

    /// <summary>The order total is held (authorized) at the payment provider; nothing captured yet.</summary>
    PaymentAuthorized = 1,

    /// <summary>Fulfilled by an operator; the held money has been captured.</summary>
    Fulfilled = 2,

    /// <summary>Cancelled before fulfilment; any hold was released.</summary>
    Cancelled = 3,
}

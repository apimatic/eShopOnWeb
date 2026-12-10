namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// Lifecycle of an order once payment is introduced. The order starts awaiting payment,
/// moves to authorized when PayPal holds the funds, fulfilled when the hold is captured,
/// and finally cancelled or (partially) refunded.
/// </summary>
public enum OrderStatus
{
    AwaitingPayment = 0,
    Authorized = 1,
    Fulfilled = 2,
    Cancelled = 3,
    PartiallyRefunded = 4,
    Refunded = 5
}

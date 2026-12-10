namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// Lifecycle of an order with respect to payment and fulfilment.
/// </summary>
public enum OrderStatus
{
    /// <summary>Placed; no payment hold exists yet (or the last attempt failed and may be retried).</summary>
    AwaitingPayment = 0,

    /// <summary>The payment provider holds the authorization but has not approved it yet (e.g. under review).</summary>
    PaymentPending = 1,

    /// <summary>The order total is held on the shopper's card; nothing has been taken yet.</summary>
    PaymentAuthorized = 2,

    /// <summary>The order was fulfilled and the held funds were captured.</summary>
    Fulfilled = 3,

    /// <summary>The order was cancelled before fulfilment; any hold was released.</summary>
    Cancelled = 4,
}

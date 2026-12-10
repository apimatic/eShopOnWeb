namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// Fulfilment state of an order. Payment detail lives on <see cref="Payment"/>.
/// </summary>
public enum OrderStatus
{
    /// <summary>Placed, no hold on the shopper's funds yet (or the previous attempt failed / expired).</summary>
    AwaitingPayment = 0,
    /// <summary>Funds are held (authorized) at PayPal; waiting for an operator to fulfil or cancel.</summary>
    PaymentAuthorized = 1,
    /// <summary>Fulfilled; the held funds were captured.</summary>
    Fulfilled = 2,
    /// <summary>Cancelled before fulfilment; any hold was released.</summary>
    Cancelled = 3
}

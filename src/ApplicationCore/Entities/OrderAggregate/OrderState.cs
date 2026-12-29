namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Fulfilment / payment lifecycle of an <see cref="Order"/>.</summary>
public enum OrderState
{
    /// <summary>Placed, no funds held yet (also the state of legacy orders).</summary>
    AwaitingPayment = 0,
    /// <summary>Funds are on hold (authorized, not captured).</summary>
    PaymentAuthorized = 1,
    /// <summary>Funds captured by the operator's fulfilment.</summary>
    Fulfilled = 2,
    /// <summary>Cancelled before fulfilment; any hold was released.</summary>
    Cancelled = 3,
    /// <summary>Part of the captured amount was refunded.</summary>
    PartiallyRefunded = 4,
    /// <summary>The whole captured amount was refunded.</summary>
    Refunded = 5
}

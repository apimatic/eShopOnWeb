namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Fulfilment / payment lifecycle of an order.</summary>
public enum OrderStatus
{
    /// <summary>Placed, no funds held yet (also the state of every pre-existing order).</summary>
    AwaitingPayment = 0,
    /// <summary>Funds are on hold at the payment processor.</summary>
    Authorized = 1,
    /// <summary>Fulfilled; the held funds were captured.</summary>
    Fulfilled = 2,
    /// <summary>Cancelled before fulfilment; any hold was released.</summary>
    Cancelled = 3,
    /// <summary>Part of the captured amount was refunded.</summary>
    PartiallyRefunded = 4,
    /// <summary>The whole captured amount was refunded.</summary>
    Refunded = 5,
}

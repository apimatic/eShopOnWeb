namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderStatus
{
    /// <summary>Placed; no usable payment hold exists yet.</summary>
    AwaitingPayment = 0,
    /// <summary>The order total is held (authorized) on the shopper's card; nothing captured yet.</summary>
    PaymentAuthorized = 1,
    /// <summary>An operator fulfilled the order and the held money was captured.</summary>
    Fulfilled = 2,
    /// <summary>Cancelled before fulfilment; any hold was released.</summary>
    Cancelled = 3
}

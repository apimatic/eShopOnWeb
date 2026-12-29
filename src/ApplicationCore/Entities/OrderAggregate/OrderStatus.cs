namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Where an order is in the pay / fulfil / refund life cycle.</summary>
public enum OrderStatus
{
    AwaitingPayment = 0,
    Authorized = 1,
    Fulfilled = 2,
    Cancelled = 3,
    PartiallyRefunded = 4,
    Refunded = 5
}

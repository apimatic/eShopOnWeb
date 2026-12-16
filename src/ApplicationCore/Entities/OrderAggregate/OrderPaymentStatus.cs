namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderPaymentStatus
{
    AwaitingPayment = 0,
    Authorizing = 1,
    Authorized = 2,
    Captured = 3,
    PartiallyRefunded = 4,
    Refunded = 5,
    Cancelled = 6
}

public enum OrderFulfillmentStatus
{
    NotFulfilled = 0,
    Fulfilled = 1,
    Cancelled = 2
}

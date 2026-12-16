namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderPaymentStatus
{
    AwaitingPayment,
    Authorized,
    Captured,
    Cancelled,
    PartiallyRefunded,
    Refunded
}

public enum OrderFulfilmentStatus
{
    NotFulfilled,
    Fulfilled,
    Cancelled
}

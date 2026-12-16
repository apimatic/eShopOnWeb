namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderPaymentStatus
{
    AwaitingPayment,
    Authorized,
    Captured,
    PartiallyRefunded,
    Refunded,
    Cancelled,
    Failed
}

public enum OrderFulfilmentStatus
{
    NotFulfilled,
    Fulfilled,
    Cancelled
}

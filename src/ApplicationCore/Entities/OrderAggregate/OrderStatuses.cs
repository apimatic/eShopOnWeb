namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderPaymentStatus
{
    AwaitingPayment,
    Authorized,
    Captured,
    PartiallyRefunded,
    Refunded,
    Voided,
    Cancelled,
    PaymentFailed
}

public enum OrderFulfilmentStatus
{
    NotFulfilled,
    Fulfilled,
    Cancelled
}

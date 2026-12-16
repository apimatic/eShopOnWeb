namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum PaymentState
{
    AwaitingPayment,
    Authorized,
    Captured,
    Cancelled,
    PartiallyRefunded,
    Refunded
}

public enum FulfilmentState
{
    NotFulfilled,
    Fulfilled,
    Cancelled
}

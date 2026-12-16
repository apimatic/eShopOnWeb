namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public enum PaymentState
{
    AwaitingPayment,
    Authorized,
    Captured,
    PartiallyRefunded,
    Refunded,
    Cancelled
}

public enum FulfilmentState
{
    NotFulfilled,
    Fulfilled,
    Cancelled
}

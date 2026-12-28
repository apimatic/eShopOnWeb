namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public enum PaymentState
{
    AwaitingPayment = 0,
    PaymentFailed = 1,
    Authorized = 2,
    Captured = 3,
    PartiallyRefunded = 4,
    Refunded = 5,
    Voided = 6
}

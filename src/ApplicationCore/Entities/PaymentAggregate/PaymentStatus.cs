namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public enum PaymentStatus
{
    AwaitingPayment = 0,
    Authorized = 1,
    Cancelled = 2,
    Captured = 3,
    PartiallyRefunded = 4,
    Refunded = 5
}

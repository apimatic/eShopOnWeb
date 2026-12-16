namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum PaymentStatus
{
    AwaitingPayment,
    Authorized,
    Captured,
    Voided,
    PartiallyRefunded,
    Refunded,
    Failed
}

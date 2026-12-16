namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum PaymentStatus
{
    Unpaid,
    Authorized,
    Captured,
    Voided,
    PartiallyRefunded,
    Refunded
}

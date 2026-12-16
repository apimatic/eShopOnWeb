namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum PaymentStatus
{
    Unpaid,
    Authorized,
    Voided,
    Captured,
    PartiallyRefunded,
    Refunded
}

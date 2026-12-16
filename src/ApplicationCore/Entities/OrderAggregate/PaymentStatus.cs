namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum PaymentStatus
{
    Pending = 0,
    Processing = 1,
    Authorized = 2,
    Captured = 3,
    Failed = 4,
    Voided = 5,
    Cancelled = 6,
    PartiallyRefunded = 7,
    Refunded = 8
}

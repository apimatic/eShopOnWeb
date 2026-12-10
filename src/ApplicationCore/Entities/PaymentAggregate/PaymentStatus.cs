namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Local mirror of the money movement for an order. PayPal owns the authoritative state;
/// this entity keeps the identifiers and statuses needed for later operator actions.
/// </summary>
public enum PaymentStatus
{
    Pending = 0,
    Authorized = 1,
    Captured = 2,
    Voided = 3,
    PartiallyRefunded = 4,
    Refunded = 5,
    Failed = 6
}

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public enum PaymentStatus
{
    AwaitingPayment = 0,
    Authorized = 1,
    Captured = 2,
    Voided = 3,
    PartiallyRefunded = 4,
    Refunded = 5,
    /// <summary>The hold went stale and could not be renewed; the shopper must pay again.</summary>
    AuthorizationExpired = 6
}

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Payment/fulfilment lifecycle of an order. Stored as text.</summary>
public enum OrderState
{
    AwaitingPayment = 0,
    Authorized = 1,
    AuthorizationExpired = 2,
    Fulfilled = 3,
    Cancelled = 4,
    PartiallyRefunded = 5,
    Refunded = 6
}

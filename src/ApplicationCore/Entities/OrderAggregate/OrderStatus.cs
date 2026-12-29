namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// Fulfilment state of an order. <see cref="Legacy"/> (0) is what every order written by the
/// storefront checkout carries: it has no payment lifecycle.
/// </summary>
public enum OrderStatus
{
    Legacy = 0,
    AwaitingPayment = 1,
    Authorized = 2,
    Fulfilled = 3,
    Cancelled = 4
}

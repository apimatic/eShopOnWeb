namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>Payment/fulfilment lifecycle of an order. Persisted as an int; AwaitingPayment (0) is the default for rows that pre-date payments.</summary>
public enum OrderStatus
{
    AwaitingPayment = 0,
    Authorized = 1,
    Fulfilled = 2,
    Cancelled = 3
}

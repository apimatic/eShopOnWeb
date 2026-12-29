namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>eShop-side lifecycle of an order's payment. PayPal-owned statuses are stored separately as strings.</summary>
public enum PaymentState
{
    AwaitingPayment = 0,
    Authorized = 1,
    Captured = 2,
    PartiallyRefunded = 3,
    Refunded = 4,
    Cancelled = 5
}

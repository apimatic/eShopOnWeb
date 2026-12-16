namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public static class OrderStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Fulfilled = "Fulfilled";
    public const string Cancelled = "Cancelled";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string CapturedAuthorization = "CAPTURED";
    public const string PartiallyRefundedCapture = "PARTIALLY_REFUNDED";
    public const string RefundedCapture = "REFUNDED";
}

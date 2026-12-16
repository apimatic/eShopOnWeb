namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public static class OrderStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled";
}

public static class FulfilmentStatuses
{
    public const string NotFulfilled = "NotFulfilled";
    public const string Fulfilled = "Fulfilled";
    public const string Cancelled = "Cancelled";
}

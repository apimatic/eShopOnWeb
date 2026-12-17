namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public static class OrderStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Fulfilled = "Fulfilled";
    public const string Cancelled = "Cancelled";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
}

public static class PaymentStatuses
{
    public const string Unpaid = "Unpaid";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string Voided = "Voided";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
}

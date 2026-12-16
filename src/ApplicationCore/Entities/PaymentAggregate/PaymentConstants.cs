namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Voided = "Voided";
    public const string Failed = "Failed";
}

public static class FulfilmentStatuses
{
    public const string Unfulfilled = "Unfulfilled";
    public const string Fulfilled = "Fulfilled";
    public const string Cancelled = "Cancelled";
}

public static class PaymentProviders
{
    public const string PayPal = "PayPal";
}

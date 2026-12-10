namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Lifecycle of the payment attached to an order.</summary>
public static class PaymentStatus
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorizing = "Authorizing";
    /// <summary>The outcome of an authorization call is not known yet; settled by the next pay call.</summary>
    public const string Unknown = "Unknown";
    public const string Authorized = "Authorized";
    public const string Capturing = "Capturing";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Voiding = "Voiding";
    public const string Cancelled = "Cancelled";
}

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Lifecycle states of an <c>Order</c> once payments are involved.</summary>
public static class OrderStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Fulfilled = "Fulfilled";
    public const string Cancelled = "Cancelled";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
}

/// <summary>Local states of an <see cref="OrderPayment"/>.</summary>
public static class PaymentStates
{
    public const string None = "None";
    public const string Authorizing = "Authorizing";
    public const string Authorized = "Authorized";
    public const string Capturing = "Capturing";
    public const string Captured = "Captured";
    public const string Voiding = "Voiding";
    public const string Voided = "Voided";
    /// <summary>The hold lapsed and PayPal will not renew it: operator action needed.</summary>
    public const string AuthorizationExpired = "AuthorizationExpired";
}

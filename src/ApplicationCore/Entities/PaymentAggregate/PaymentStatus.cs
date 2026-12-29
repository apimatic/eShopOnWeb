namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Lifecycle of an order's payment. Stored as text.</summary>
public static class PaymentStatus
{
    public const string AwaitingPayment = "AWAITING_PAYMENT";
    /// <summary>A PayPal authorize call is (or may be) in flight; resolved on the next pay request.</summary>
    public const string Authorizing = "AUTHORIZING";
    public const string Authorized = "AUTHORIZED";
    public const string Capturing = "CAPTURING";
    public const string Captured = "CAPTURED";
    public const string Voided = "VOIDED";
    public const string Cancelled = "CANCELLED";
    public const string AuthorizationExpired = "AUTHORIZATION_EXPIRED";
    public const string PayerActionRequired = "PAYER_ACTION_REQUIRED";
    public const string PaymentFailed = "PAYMENT_FAILED";
}

public static class RefundState
{
    public const string Requested = "REQUESTED";
    public const string Pending = "PENDING";
    public const string Completed = "COMPLETED";
    public const string Failed = "FAILED";
}

public static class SavedCardState
{
    public const string Active = "ACTIVE";
    public const string Deleting = "DELETING";
    public const string Deleted = "DELETED";
}

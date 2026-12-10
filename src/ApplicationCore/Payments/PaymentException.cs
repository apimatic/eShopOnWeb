using System;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// Why a payment operation did not succeed. Each code maps to one caller-facing HTTP status at the API boundary,
/// so a provider refusal of the caller's request stays distinct from the provider being unavailable.
/// </summary>
public enum PaymentErrorCode
{
    /// <summary>The caller's request is malformed.</summary>
    Validation,

    /// <summary>The order / saved card does not exist or does not belong to the caller.</summary>
    NotFound,

    /// <summary>The order is not in a state that allows the action.</summary>
    InvalidState,

    /// <summary>The same action is already running for this order / card.</summary>
    OperationInProgress,

    /// <summary>The refund would exceed what is still refundable on the capture.</summary>
    RefundExceedsCapturedAmount,

    /// <summary>An idempotency key was reused with a different request.</summary>
    IdempotencyKeyReused,

    /// <summary>The card issuer or provider declined the payment.</summary>
    Declined,

    /// <summary>The provider rejected the request as invalid (e.g. a malformed card).</summary>
    ProviderRejected,

    /// <summary>The provider asked for a shopper challenge (3-D Secure) in a browser — not supported headless.</summary>
    PayerActionRequired,

    /// <summary>A stale authorization can no longer be renewed; the operator must cancel and ask for a new payment.</summary>
    AuthorizationNotRenewable,

    /// <summary>The provider could not be reached or failed; nothing was done.</summary>
    ProviderUnavailable,

    /// <summary>The application's own provider credentials or permissions were refused.</summary>
    ProviderConfiguration,

    /// <summary>The connection failed after the provider may have acted. Repeating the request settles it.</summary>
    OutcomeUnknown,
}

/// <summary>
/// A payment operation failure carrying a caller-safe message and, when the provider answered, the provider's
/// correlation id (PayPal <c>debug_id</c>) and issue code for support.
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(PaymentErrorCode code, string message, Exception? innerException = null,
        string? providerDebugId = null, string? providerIssue = null, int? providerStatusCode = null)
        : base(message, innerException)
    {
        Code = code;
        ProviderDebugId = providerDebugId;
        ProviderIssue = providerIssue;
        ProviderStatusCode = providerStatusCode;
    }

    public PaymentErrorCode Code { get; }

    /// <summary>PayPal's <c>debug_id</c> for the failed call, when PayPal answered with one.</summary>
    public string? ProviderDebugId { get; }

    /// <summary>PayPal's issue code (e.g. from <c>details[].issue</c>), when present.</summary>
    public string? ProviderIssue { get; }

    public int? ProviderStatusCode { get; }
}

using System;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public enum PaymentErrorKind
{
    /// <summary>The order / saved card does not exist for this caller.</summary>
    NotFound,

    /// <summary>The request conflicts with the current state (already paid, already settled, in progress, ...).</summary>
    Conflict,

    /// <summary>The request itself is invalid.</summary>
    Validation,

    /// <summary>The provider declined the payment (card declined / authorization denied / capture declined).</summary>
    Declined,

    /// <summary>The provider rejected the request (4xx) — the caller or operator can act on it.</summary>
    ProviderRejected,

    /// <summary>The provider could not be used (5xx, our credentials, our quota, an unreadable reply to a failed call).</summary>
    ProviderUnavailable,

    /// <summary>The provider may have acted but we could not confirm it. Repeating the same request settles it.</summary>
    OutcomeUnknown,

    /// <summary>The provider asks the shopper to complete a challenge in a browser (e.g. 3-D Secure). Not supported.</summary>
    PayerActionRequired,

    /// <summary>The authorization is stale and can no longer be renewed; the shopper must pay again.</summary>
    AuthorizationNotRenewable,
}

/// <summary>
/// A payment flow failure with a caller-safe message. Never carries card data. <see cref="ProviderDebugId"/>
/// is PayPal's correlation id (debug_id) for support follow-up.
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(PaymentErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public PaymentErrorKind Kind { get; }
    public int? ProviderStatusCode { get; init; }
    public string? ProviderDebugId { get; init; }
    public string? ProviderErrorName { get; init; }
    public string? ProviderIssue { get; init; }

    public static PaymentException NotFound(string message) => new(PaymentErrorKind.NotFound, message);
    public static PaymentException Conflict(string message) => new(PaymentErrorKind.Conflict, message);
    public static PaymentException Invalid(string message) => new(PaymentErrorKind.Validation, message);
}

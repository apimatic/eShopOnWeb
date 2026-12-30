using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>How a billing failure should be presented to the caller.</summary>
public enum BillingErrorKind
{
    /// <summary>The caller sent something invalid (unknown plan, malformed input).</summary>
    InvalidRequest,
    /// <summary>The subscription does not exist or does not belong to the caller.</summary>
    NotFound,
    /// <summary>The request conflicts with the subscription's current state.</summary>
    Conflict,
    /// <summary>The billing provider refused the request for a business reason the caller can act on.</summary>
    Rejected,
    /// <summary>The billing provider is unreachable, failing, rate-limiting us or misconfigured; the caller did nothing wrong.</summary>
    ProviderUnavailable,
    /// <summary>A write was sent but its outcome could not be confirmed either way.</summary>
    OutcomeUnknown,
}

/// <summary>
/// A billing failure carrying a caller-safe message. The message never contains provider internals,
/// SDK type names or personal data.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public BillingErrorKind Kind { get; }
}

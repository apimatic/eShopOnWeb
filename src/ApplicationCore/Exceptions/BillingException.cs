using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The single failure type the subscription-billing capability surfaces to its callers. The
/// <see cref="Message"/> is always caller-safe (no provider payloads, URLs or exception type names).
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailureKind kind, string message, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The billing provider's HTTP status, when it answered.</summary>
    public int? ProviderStatusCode { get; }
}

public enum BillingFailureKind
{
    /// <summary>The caller's request is invalid (e.g. a plan handle that is not offered).</summary>
    InvalidRequest,

    /// <summary>The same write is already in progress for this caller.</summary>
    Conflict,

    /// <summary>The billing provider refused the request for a business reason the caller can read.</summary>
    Rejected,

    /// <summary>The write may have happened; its outcome will be settled by a later read.</summary>
    OutcomePending,

    /// <summary>The billing provider could not be reached, timed out, or is throttling us.</summary>
    Unavailable,

    /// <summary>The billing provider failed or rejected our own configuration/credentials.</summary>
    ProviderError,
}

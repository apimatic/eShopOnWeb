using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>What kind of billing failure occurred; decides the status the caller sees.</summary>
public enum BillingFailureKind
{
    /// <summary>The caller sent something invalid (unknown plan, missing field).</summary>
    InvalidRequest,
    /// <summary>The subscription does not exist or is not the caller's.</summary>
    NotFound,
    /// <summary>The subscription's current state does not allow the operation.</summary>
    Conflict,
    /// <summary>The billing provider refused the request (validation).</summary>
    Rejected,
    /// <summary>The billing provider is throttling us.</summary>
    RateLimited,
    /// <summary>The billing provider failed, is unreachable, rejected our credentials or answered unreadably.</summary>
    ProviderUnavailable,
    /// <summary>The request ran out of time; a write may or may not have been applied — retrying is safe.</summary>
    Timeout,
}

/// <summary>
/// A billing failure carrying only a caller-safe message. The provider's raw exception is the inner exception.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(BillingFailureKind kind, string message, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The HTTP status the billing provider answered with, when it answered at all.</summary>
    public int? ProviderStatusCode { get; }
}

using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>What kind of failure a billing call hit — decides what the caller is told.</summary>
public enum BillingFailureKind
{
    /// <summary>The caller asked for something invalid (e.g. a plan that is not offered).</summary>
    InvalidRequest,
    /// <summary>The billing provider refused the request on its merits (validation).</summary>
    Rejected,
    /// <summary>The provider throttled us, or the catalog could not be read in full; retry later.</summary>
    Unavailable,
    /// <summary>The provider did not answer in time, or could not be reached.</summary>
    Timeout,
    /// <summary>
    /// Our side is misconfigured or our credentials were refused, or the provider answered with
    /// something unusable. Not the caller's fault.
    /// </summary>
    ProviderFailure,
}

/// <summary>
/// A billing call failed. <see cref="Exception.Message"/> is safe to show to the caller; provider
/// detail stays in <see cref="Exception.InnerException"/> and the logs.
/// </summary>
public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(BillingFailureKind kind, string message,
        IReadOnlyList<string>? details = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Details = details ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>Caller-safe detail lines (e.g. the provider's validation messages).</summary>
    public IReadOnlyList<string> Details { get; }
}

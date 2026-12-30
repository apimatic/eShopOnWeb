using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>What kind of failure a billing operation ran into; the API boundary maps each kind to one HTTP status.</summary>
public enum SubscriptionBillingErrorKind
{
    /// <summary>The caller's request is malformed or names something that is not on offer (400).</summary>
    InvalidRequest,
    /// <summary>The subscription does not exist or does not belong to the caller (404).</summary>
    NotFound,
    /// <summary>The subscription is in a state that does not allow the operation (409).</summary>
    Conflict,
    /// <summary>The billing provider refused the request (422); <see cref="SubscriptionBillingException.Details"/> carries its messages.</summary>
    Rejected,
    /// <summary>The billing provider failed, is misconfigured, or rejected our credentials (502).</summary>
    ProviderFailure,
    /// <summary>The billing provider could not be reached in time, or the outcome is not yet known; retrying is safe (503).</summary>
    Unavailable,
}

/// <summary>
/// The single failure type the subscription billing integration surfaces. Messages are caller-safe:
/// they never carry SDK type names, URLs, credentials or request bodies.
/// </summary>
public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(SubscriptionBillingErrorKind kind, string message,
        IReadOnlyList<string>? details = null, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Details = details ?? Array.Empty<string>();
        ProviderStatusCode = providerStatusCode;
    }

    public SubscriptionBillingErrorKind Kind { get; }

    /// <summary>Provider-supplied, user-facing reasons (e.g. Maxio validation messages). Empty when there are none.</summary>
    public IReadOnlyList<string> Details { get; }

    /// <summary>The HTTP status the billing provider answered with, when it answered at all.</summary>
    public int? ProviderStatusCode { get; }
}

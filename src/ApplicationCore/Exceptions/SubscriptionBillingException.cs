using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum SubscriptionFailureKind
{
    /// <summary>The caller asked for something invalid (e.g. a plan this shop does not offer).</summary>
    InvalidRequest,
    /// <summary>The subscription does not exist or is not owned by the caller.</summary>
    NotFound,
    /// <summary>The subscription is in a state that does not allow the operation.</summary>
    Conflict,
    /// <summary>The billing system refused the request for a reason the caller can act on.</summary>
    Rejected,
    /// <summary>The billing system failed, is misconfigured or returned something unreadable.</summary>
    Unavailable,
    /// <summary>The billing system did not answer in time or could not be reached.</summary>
    TimedOut
}

/// <summary>
/// The single failure type of the subscription billing layer. Messages are caller-safe.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionFailureKind Kind { get; }

    public SubscriptionBillingException(SubscriptionFailureKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}

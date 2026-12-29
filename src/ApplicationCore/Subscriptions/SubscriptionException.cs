using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public enum SubscriptionFailure
{
    /// <summary>The requested plan is not one the application offers.</summary>
    PlanNotOffered,
    /// <summary>No such subscription for this caller.</summary>
    NotFound,
    /// <summary>The subscription's state does not allow the operation.</summary>
    InvalidState,
    /// <summary>The billing system refused the request (validation).</summary>
    Rejected,
    /// <summary>The billing system could not serve the request (down, auth, throttled, unreadable).</summary>
    ProviderUnavailable,
    /// <summary>A write was sent but its effect could not be confirmed.</summary>
    UnknownOutcome,
}

public sealed class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }
}

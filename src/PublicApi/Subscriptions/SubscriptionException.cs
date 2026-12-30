using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public enum SubscriptionFailure { BadRequest, Unauthorized, NotFound, Refused, Unavailable, Timeout }

/// <summary>Caller-safe failure; never carries SDK type names.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
    }
}

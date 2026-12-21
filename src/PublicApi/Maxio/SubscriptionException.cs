using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public enum SubscriptionFailure
{
    PlanNotOffered,      // 400
    Unprocessable,       // 422 - Maxio refused the request, message is safe to show
    Unauthorized,        // 401
    InProgress,          // 409 - another request for the same subscription is in flight
    Pending,             // 202 - outcome unknown; will be settled by reconciliation on the next call
    ProviderUnavailable, // 502
    ProviderTimeout      // 504
}

/// <summary>Application-level failure; Message is always caller-safe.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }
    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
    }
}

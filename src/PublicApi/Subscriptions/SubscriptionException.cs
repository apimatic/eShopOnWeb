using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public enum SubscriptionFailure
{
    InvalidRequest,   // 400: e.g. a plan handle the family does not offer
    NotFound,         // 404: also used for "not your subscription"
    Conflict,         // 409: state does not allow the change
    Rejected,         // 422: Maxio refused the request
    Unavailable,      // 503: our quota / concurrency
    Upstream,         // 502: Maxio down, misconfigured credentials, unreadable answer
    Timeout           // 504: budget exhausted
}

/// <summary>A caller-safe failure of a subscription operation.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }

    public int StatusCode => Failure switch
    {
        SubscriptionFailure.InvalidRequest => 400,
        SubscriptionFailure.NotFound => 404,
        SubscriptionFailure.Conflict => 409,
        SubscriptionFailure.Rejected => 422,
        SubscriptionFailure.Unavailable => 503,
        SubscriptionFailure.Timeout => 504,
        _ => 502
    };
}

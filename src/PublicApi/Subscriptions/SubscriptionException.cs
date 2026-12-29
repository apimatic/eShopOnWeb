using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public enum SubscriptionFailure
{
    /// <summary>Caller input invalid (maps to 400).</summary>
    BadRequest,
    /// <summary>Plan / subscription not found or not the caller's (maps to 404).</summary>
    NotFound,
    /// <summary>Request is valid but not applicable to the current state (maps to 409).</summary>
    Conflict,
    /// <summary>Maxio rejected the caller's request (maps to 422).</summary>
    Rejected,
    /// <summary>Maxio unavailable, misconfigured or answered unreadably (maps to 502).</summary>
    Upstream,
    /// <summary>Maxio throttled us (maps to 503).</summary>
    Unavailable,
    /// <summary>Budget elapsed (maps to 504).</summary>
    Timeout,
}

public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    /// <summary>
    /// True when a write may or may not have been carried out by Maxio (dropped call, timeout, 5xx,
    /// or a 4xx that can mean "already exists"). The caller settles it with a read instead of reporting failure.
    /// </summary>
    public bool OutcomeUnsettled { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, bool outcomeUnsettled = false, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        OutcomeUnsettled = outcomeUnsettled;
    }

    public int HttpStatus => Failure switch
    {
        SubscriptionFailure.BadRequest => 400,
        SubscriptionFailure.NotFound => 404,
        SubscriptionFailure.Conflict => 409,
        SubscriptionFailure.Rejected => 422,
        SubscriptionFailure.Unavailable => 503,
        SubscriptionFailure.Timeout => 504,
        _ => 502,
    };
}

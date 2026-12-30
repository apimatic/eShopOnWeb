using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public enum SubscriptionFailure
{
    BadRequest,
    Unauthorized,
    NotFound,
    Rejected,      // Maxio refused the request on its merits (422)
    Unavailable,   // transport / timeout / throttling: try again
    Upstream       // our credentials, config or an unreadable answer
}

/// <summary>Caller-safe failure; the message never carries SDK or provider internals.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }
}

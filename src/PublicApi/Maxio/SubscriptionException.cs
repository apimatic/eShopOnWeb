using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public enum SubscriptionFailure { BadRequest, NotFound, Unprocessable, Upstream, Unavailable, UnknownOutcome }

/// <summary>Caller-safe failure of a subscription operation; mapped to an HTTP status at the endpoint.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Kind { get; }

    public SubscriptionException(SubscriptionFailure kind, string message, Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
    }

    public int StatusCode => Kind switch
    {
        SubscriptionFailure.BadRequest => 400,
        SubscriptionFailure.NotFound => 404,
        SubscriptionFailure.Unprocessable => 422,
        SubscriptionFailure.Unavailable => 503,
        SubscriptionFailure.UnknownOutcome => 504,
        _ => 502,
    };
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public enum SubscriptionFailure
{
    /// <summary>The caller asked for something invalid (unknown plan handle, same plan...).</summary>
    BadRequest,
    /// <summary>The subscription (or customer) is not the caller's / does not exist.</summary>
    NotFound,
    /// <summary>Maxio rejected the request for a reason the caller can act on.</summary>
    Rejected,
    /// <summary>Maxio (or our credentials / connectivity to it) is the problem, not the caller.</summary>
    ProviderUnavailable,
    /// <summary>Maxio did not answer in time.</summary>
    ProviderTimeout,
}

/// <summary>The one failure type the subscription service exposes; carries only caller-safe text.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }

    public int HttpStatus => Failure switch
    {
        SubscriptionFailure.BadRequest => 400,
        SubscriptionFailure.NotFound => 404,
        SubscriptionFailure.Rejected => 422,
        SubscriptionFailure.ProviderTimeout => 504,
        _ => 502,
    };
}

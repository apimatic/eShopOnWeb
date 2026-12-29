using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A failure of a subscription operation, already translated to a caller-safe HTTP status.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

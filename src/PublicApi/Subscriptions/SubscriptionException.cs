using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A caller-safe failure of a subscription operation, carrying the HTTP status to answer with.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

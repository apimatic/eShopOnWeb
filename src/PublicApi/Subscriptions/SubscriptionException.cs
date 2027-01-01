using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A failure with a caller-safe message and the HTTP status to present.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

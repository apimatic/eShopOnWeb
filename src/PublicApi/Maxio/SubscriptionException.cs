using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure of a subscription operation, carrying the caller-safe message and the HTTP status to answer with.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

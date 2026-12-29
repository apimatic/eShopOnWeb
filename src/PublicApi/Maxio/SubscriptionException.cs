using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure with a caller-safe message and the HTTP status the caller should see.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

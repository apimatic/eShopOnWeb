using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure of a subscription operation, carrying the HTTP status the caller should see and a caller-safe message.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

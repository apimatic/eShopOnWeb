using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Caller-safe failure carrying the HTTP status the endpoint should answer with.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Caller-safe failure of the subscription capability, carrying the HTTP status to answer with.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

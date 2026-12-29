using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure of a subscription operation, already carrying the status the caller should see.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

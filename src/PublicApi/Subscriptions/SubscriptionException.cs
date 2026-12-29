using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// A subscription failure already translated to the HTTP status the caller should see.
/// The message is caller-safe (never an SDK exception message).
/// </summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

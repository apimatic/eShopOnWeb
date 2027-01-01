using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription operation failed in a way the caller can be told about. <see cref="StatusCode"/>
/// is the HTTP status the boundary should answer with; <see cref="Message"/> is caller-safe.
/// </summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

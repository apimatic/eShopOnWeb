using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Caller-safe failure carrying the HTTP status the endpoint should answer with.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    /// <summary>
    /// True when nothing can have been applied at the billing system (refused outright, or only reads were made),
    /// so the app's claim may be released. False when the outcome of a write is unknown.
    /// </summary>
    public bool Definitive { get; }

    public SubscriptionException(int statusCode, string message, bool definitive = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Definitive = definitive;
    }
}

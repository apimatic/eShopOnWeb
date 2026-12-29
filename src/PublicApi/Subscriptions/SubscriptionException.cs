using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// A subscription operation outcome that is not a success, already translated to the HTTP status the caller gets.
/// The message is caller-safe (never an SDK exception message).
/// </summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when the provider may or may not have acted (dropped connection, timeout, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public SubscriptionException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A failure already translated to a caller-safe status and message.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }

    /// <summary>True when a write may have been applied by Maxio (transport failure, timeout, unreadable body).</summary>
    public bool OutcomeUnknown { get; }
}

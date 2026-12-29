using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Caller-safe failure of a subscription operation; Status is the HTTP status to answer with.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(int status, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }

    /// <summary>True when the billing system may or may not have acted (timeout, dropped connection, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }
}

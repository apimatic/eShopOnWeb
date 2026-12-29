using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Caller-safe failure of a subscription operation; carries the HTTP status to answer with.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(int status, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }
    public bool OutcomeUnknown { get; }
}

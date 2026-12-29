using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Caller-safe failure of a subscription operation. Message never carries provider or SDK internals.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may have taken effect at Maxio but its result could not be read.</summary>
    public bool OutcomeUnknown { get; }

    public SubscriptionException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}

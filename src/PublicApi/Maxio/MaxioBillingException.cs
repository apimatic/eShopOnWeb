using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A billing request the app cannot carry out: a 4xx (or 5xx) status and a caller-safe reason.</summary>
public class MaxioBillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may have reached Maxio although we did not see its answer.</summary>
    public bool OutcomeUnknown { get; }

    public MaxioBillingException(int statusCode, string reason, bool outcomeUnknown = false, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}

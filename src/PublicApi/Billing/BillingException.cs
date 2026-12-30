using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out: the status and reason go straight to the caller.</summary>
public sealed class BillingException : Exception
{
    public int StatusCode { get; }
    /// <summary>True when a write may or may not have reached Maxio.</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}

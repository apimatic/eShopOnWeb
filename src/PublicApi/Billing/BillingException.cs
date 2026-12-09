using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// A request the app cannot carry out. Carries the HTTP status (4xx for caller-fixable) and a reason.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may have reached Maxio although no usable answer came back.</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int statusCode, string reason, Exception? inner = null, bool outcomeUnknown = false) : base(reason, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}

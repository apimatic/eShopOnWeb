using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out a request. <see cref="Status"/> is the HTTP status the endpoint answers with.
/// </summary>
public class BillingException : Exception
{
    public int Status { get; }

    /// <summary>True when a write may have taken effect although no answer was read.</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int status, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }
}

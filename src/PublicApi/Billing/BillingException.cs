using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out a billing request. <see cref="Status"/> is the HTTP status the caller gets
/// (always 4xx or 5xx) and <see cref="Exception.Message"/> is the reason shown to the caller.
/// </summary>
public class BillingException : Exception
{
    public BillingException(int status, string message, bool outcomeUnknown = false, Exception? inner = null) : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }

    /// <summary>True when a write may have taken effect at Maxio although the call failed.</summary>
    public bool OutcomeUnknown { get; }
}

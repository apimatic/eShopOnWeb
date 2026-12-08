using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out: answered with <see cref="Status"/> and the message as the reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    /// <summary>True when a write may have landed at Maxio and could not be confirmed either way.</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int status, string message, Exception? inner = null, bool outcomeUnknown = false) : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }
}

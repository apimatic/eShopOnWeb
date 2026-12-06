using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out: surfaced to the caller as a 4xx/5xx with the reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    /// <summary>True when the status was relayed from a Maxio answer (as opposed to this app's own refusal).</summary>
    public bool FromMaxio { get; }

    public BillingException(int status, string message, bool fromMaxio = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        FromMaxio = fromMaxio;
    }
}

/// <summary>No usable answer from Maxio: a write that raised this may still have been carried out.</summary>
public class MaxioUnknownOutcomeException : BillingException
{
    public MaxioUnknownOutcomeException(string message, Exception inner)
        : base(503, message, false, inner) { }
}

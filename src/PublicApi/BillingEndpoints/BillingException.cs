using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>A failure the endpoint answers with a status and a caller-safe reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    /// <summary>True when the provider may have acted (transport failure, timeout, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int status, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }
}

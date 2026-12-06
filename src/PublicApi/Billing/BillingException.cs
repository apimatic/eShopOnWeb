using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An answer the app gives when it cannot carry out a request: a status and a reason for the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write's outcome could not be settled; its claim must stay in place.</summary>
    public bool OutcomeUnknown { get; init; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The app cannot carry out a request; carries the HTTP status and a caller-safe reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when the provider may have applied the write although no answer was read.</summary>
    public bool OutcomeUnknown { get; init; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the application cannot carry out; the middleware answers with <see cref="StatusCode"/> and the message as the reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when the connection failed after Maxio may already have acted.</summary>
    public bool OutcomeUnknown { get; init; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

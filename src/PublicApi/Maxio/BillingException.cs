using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out; carries the HTTP status and the reason shown to the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    /// <summary>True when the provider may have acted (timeout, dropped connection, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}

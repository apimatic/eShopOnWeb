using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// A request the app cannot carry out. Carries the HTTP status and the reason returned to the caller.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may or may not have reached Maxio (timeout, dropped connection, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; init; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

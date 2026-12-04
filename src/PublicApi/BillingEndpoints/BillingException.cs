using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// A request the app cannot carry out. Carries the HTTP status the caller gets (4xx for the caller's
/// problem, 5xx when the billing provider is unavailable) and a caller-safe reason.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

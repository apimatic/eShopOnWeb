using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out a billing request. Carries the HTTP status and a caller-safe reason;
/// ExceptionMiddleware turns it into a 4xx/5xx response.
/// </summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The app cannot carry out a request: surfaces as an HTTP 4xx (or 5xx) with the reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

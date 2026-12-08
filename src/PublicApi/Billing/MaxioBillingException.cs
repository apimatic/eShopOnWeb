using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The app cannot carry out the request: answered as a 4xx (or 5xx) with a reason.</summary>
public class MaxioBillingException : Exception
{
    public int StatusCode { get; }

    public MaxioBillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>The app cannot carry out the request: answered as an HTTP status with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

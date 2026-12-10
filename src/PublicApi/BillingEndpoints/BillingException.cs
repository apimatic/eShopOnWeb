using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>A request the app cannot carry out; the status and reason go straight to the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

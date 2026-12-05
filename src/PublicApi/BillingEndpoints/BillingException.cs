using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>An error the billing endpoints answer with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

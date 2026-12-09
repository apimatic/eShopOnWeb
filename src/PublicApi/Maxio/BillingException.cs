using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The app cannot carry out the request: carries the 4xx/5xx status and a reason for the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

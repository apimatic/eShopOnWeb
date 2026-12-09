using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>An application-level refusal: carries the 4xx/5xx status and the reason given to the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

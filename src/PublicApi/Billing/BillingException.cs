using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An expected refusal: carries the HTTP status and the reason returned to the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

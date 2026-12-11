using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A caller-safe billing failure carrying the HTTP status the API should answer with.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

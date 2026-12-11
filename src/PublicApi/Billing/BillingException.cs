using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An expected failure: the app cannot carry out the request. Mapped to a 4xx/5xx with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

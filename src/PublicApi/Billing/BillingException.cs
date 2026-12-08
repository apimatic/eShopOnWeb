using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An expected failure the API answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

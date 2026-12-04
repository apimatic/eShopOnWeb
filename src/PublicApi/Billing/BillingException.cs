using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An error the billing endpoints answer with a status code and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

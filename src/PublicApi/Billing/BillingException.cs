using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An answer the app gives instead of carrying out a request: status plus a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

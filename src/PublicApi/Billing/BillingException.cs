using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out: surfaces as a 4xx (or 5xx) with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An expected refusal: the app cannot carry out the request. Answered as a 4xx (or 502/503) with the reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}

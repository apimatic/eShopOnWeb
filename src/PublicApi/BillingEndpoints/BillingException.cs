using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>A request the app cannot carry out; surfaces as a 4xx (or 502/503 for provider faults) with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure in the billing integration, already carrying the HTTP status the caller should see.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

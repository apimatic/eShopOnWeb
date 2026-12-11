using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure of the billing integration, carrying the HTTP status and a caller-safe message.</summary>
public class MaxioBillingException : Exception
{
    public int StatusCode { get; }

    public MaxioBillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

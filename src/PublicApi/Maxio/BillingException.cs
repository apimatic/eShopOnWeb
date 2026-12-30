using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure already translated into a caller-safe HTTP status and message.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

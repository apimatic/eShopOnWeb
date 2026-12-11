using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure of the billing integration, already carrying the HTTP status the caller should see.</summary>
public class MaxioException : Exception
{
    public MaxioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

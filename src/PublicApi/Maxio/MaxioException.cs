using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out: carries the HTTP status and a caller-safe reason.</summary>
public class MaxioException : Exception
{
    public int StatusCode { get; }

    public MaxioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

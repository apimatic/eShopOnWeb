using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>An error the app can report to the caller: carries the HTTP status and a reason.</summary>
public class MaxioException : Exception
{
    public int StatusCode { get; }

    public MaxioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

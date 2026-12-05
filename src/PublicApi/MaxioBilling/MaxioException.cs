using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>A request the app cannot carry out: the endpoint answers with <see cref="StatusCode"/> and the message.</summary>
public class MaxioException : Exception
{
    public int StatusCode { get; }

    public MaxioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

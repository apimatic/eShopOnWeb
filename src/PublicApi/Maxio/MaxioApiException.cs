using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A request the app cannot carry out. Carries the HTTP status (4xx for the caller, 5xx for Maxio/transport
/// trouble) and a caller-safe reason. Translated to a response by ExceptionMiddleware.
/// </summary>
public class MaxioApiException : Exception
{
    public int StatusCode { get; }

    public MaxioApiException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

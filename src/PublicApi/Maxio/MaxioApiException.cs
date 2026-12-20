using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Represents a non-successful response from the Maxio API. The raw response body is kept
/// for logging; callers should surface a safe, generic message to clients.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string? responseBody, string message)
        : this(statusCode, responseBody, message, null)
    {
    }

    public MaxioApiException(HttpStatusCode statusCode, string? responseBody, string message, Exception? innerException)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }

    public string? ResponseBody { get; }
}

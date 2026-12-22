using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio API returns a non-success response. The message is derived from
/// the API error payload when it can be parsed (the spec models errors as an
/// <c>errors</c> array/array-map), and falls back to the raw response body.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message, string? rawBody = null)
        : base(message)
    {
        StatusCode = statusCode;
        RawBody = rawBody;
    }

    public HttpStatusCode StatusCode { get; }

    public string? RawBody { get; }
}
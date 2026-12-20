using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A Maxio API request failed. Only error messages returned by Maxio are carried;
/// credentials and request payloads are never included.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message, IReadOnlyList<string>? errors = null)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// Maxio rejected a request as a duplicate submission (HTTP 409 or an equivalent error).
/// The original request may have succeeded, so callers must reconcile before retrying.
/// </summary>
public sealed class MaxioConflictException : MaxioApiException
{
    public MaxioConflictException(HttpStatusCode statusCode, string message, IReadOnlyList<string>? errors = null)
        : base(statusCode, message, errors)
    {
    }
}

/// <summary>
/// Maxio throttled the request (HTTP 429) and retries were exhausted.
/// </summary>
public sealed class MaxioRateLimitException : MaxioApiException
{
    public MaxioRateLimitException(string message, IReadOnlyList<string>? errors = null)
        : base(HttpStatusCode.TooManyRequests, message, errors)
    {
    }
}

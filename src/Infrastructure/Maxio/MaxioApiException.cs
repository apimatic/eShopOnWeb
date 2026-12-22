using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio Billing API returns an unexpected (non-success) response.
/// <see cref="StatusCode"/> carries the upstream HTTP status code so callers and the
/// API exception middleware can map it onto an appropriate response.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    /// <summary>The HTTP status code returned by the Maxio Billing API.</summary>
    public int StatusCode { get; }

    /// <summary>Error details parsed from the Maxio error response body, when available.</summary>
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// Thrown when the Maxio integration is used without the required configuration
/// (API key / subdomain / product family handle). Mapped to HTTP 503.
/// </summary>
public class MaxioConfigurationException : MaxioApiException
{
    public MaxioConfigurationException(string message)
        : base((int)HttpStatusCode.ServiceUnavailable, message)
    {
    }
}
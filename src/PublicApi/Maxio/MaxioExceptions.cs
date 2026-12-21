using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thrown when the Maxio integration is not fully configured (missing API key or base address).
/// Mapped to HTTP 503 Service Unavailable by the API exception middleware.
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when the Maxio API returns an error response. The upstream HTTP status and error messages are
/// preserved so callers can distinguish, e.g., a duplicate-submission 409 (Maxio "uniqueness_token"
/// duplicate-prevention rejection) from a validation 422.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? detail = null)
        : base(detail ?? (errors.Count > 0 ? string.Join("; ", errors) : $"Maxio API request failed with status {(int)statusCode}."))
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    /// <summary>The HTTP status code returned by the Maxio API.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>Error messages parsed from the Maxio error payload, when present.</summary>
    public IReadOnlyList<string> Errors { get; }

    public int StatusCodeInt => (int)StatusCode;
}
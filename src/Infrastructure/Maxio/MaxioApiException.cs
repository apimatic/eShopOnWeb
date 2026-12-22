using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio Billing API returns a non-success response. Carries the upstream
/// status code and the error messages parsed from the Maxio error payload.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    /// <summary>The HTTP status code returned by the Maxio API.</summary>
    public int StatusCode { get; }

    /// <summary>Error messages parsed from the Maxio error payload, when available.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>True when the upstream failure is a 4xx client error (as opposed to a 5xx server error).</summary>
    public bool IsClientError => StatusCode >= 400 && StatusCode < 500;
}
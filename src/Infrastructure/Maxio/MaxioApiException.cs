using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio API returns a non-success status code, or when Maxio is not configured.
/// </summary>
public class MaxioApiException : Exception
{
    /// <summary>
    /// The HTTP status code returned by Maxio (503 when the integration is not configured).
    /// </summary>
    public int StatusCode { get; }

    /// <summary>
    /// Human-readable error messages reported by Maxio (never empty).
    /// </summary>
    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? message = null)
        : base(message ?? $"Maxio API request failed with status {statusCode}: {string.Join(" ", errors)}")
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }
}
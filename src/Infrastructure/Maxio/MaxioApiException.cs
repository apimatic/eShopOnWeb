using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Raised when the Maxio API returns a non-success status code or cannot be reached.
/// </summary>
public class MaxioApiException : Exception
{
    /// <summary>HTTP status code returned by Maxio, or 0 when the API could not be reached / timed out.</summary>
    public int StatusCode { get; }

    /// <summary>Error messages reported by Maxio, when the response carried any.</summary>
    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? message = null)
        : base(message ?? BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors)
    {
        var detail = errors is { Count: > 0 } ? string.Join(" ", errors) : null;
        return detail is null
            ? $"The Maxio API request failed with HTTP status {statusCode}."
            : $"The Maxio API request failed with HTTP status {statusCode}: {detail}";
    }
}
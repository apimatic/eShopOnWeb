using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio API returns a non-success status code. <see cref="StatusCode"/> is the
/// upstream HTTP status; <see cref="Errors"/> carries the flattened messages from the spec's
/// error models (e.g. Error-List-Response: { "errors": [ ... ] }).
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(BuildMessage(message, errors), innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    /// <summary>The HTTP status code returned by Maxio.</summary>
    public int StatusCode { get; }

    /// <summary>Flattened validation/error messages from the Maxio error response body, when present.</summary>
    public IReadOnlyList<string> Errors { get; }

    private static string BuildMessage(string message, IReadOnlyList<string>? errors)
    {
        return errors is { Count: > 0 }
            ? $"{message} Maxio reported: {string.Join("; ", errors)}"
            : message;
    }
}
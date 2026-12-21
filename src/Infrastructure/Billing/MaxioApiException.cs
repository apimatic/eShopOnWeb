using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Thrown when the Maxio Advanced Billing API returns an unexpected error.
/// Carries the HTTP status code and the error messages reported by Maxio so callers
/// can map failures onto meaningful API responses.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? requestPath = null)
        : base(BuildMessage(statusCode, errors, requestPath))
    {
        StatusCode = statusCode;
        Errors = errors;
        RequestPath = requestPath;
    }

    /// <summary>The HTTP status code returned by Maxio.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>Error messages reported by Maxio, when the response body contained any.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>The Maxio request path that failed (without base address), for logging/diagnostics.</summary>
    public string? RequestPath { get; }

    /// <summary>True when Maxio rejected the request because a reference value is already taken.</summary>
    public bool IsDuplicateReference =>
        (int)StatusCode == Status422 &&
        Errors.Any(e => e.Contains("must be unique", StringComparison.OrdinalIgnoreCase) ||
                        e.Contains("has been taken", StringComparison.OrdinalIgnoreCase));

    private const int Status422 = 422;

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? requestPath)
    {
        var detail = errors.Count > 0 ? string.Join(" ", errors) : "no error details provided";
        return $"Maxio API request failed{(requestPath is null ? "" : $" ({requestPath})")}: " +
               $"{(int)statusCode} {statusCode} - {detail}";
    }
}
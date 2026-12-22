using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when the Maxio Advanced Billing API returns a non-success response.
/// Carries the upstream status code and the validation/error messages so callers
/// can map them onto their own API responses.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? responseBody = null)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
        ResponseBody = responseBody;
    }

    /// <summary>The HTTP status code returned by the Maxio API.</summary>
    public int StatusCode { get; }

    /// <summary>Validation or error messages reported by the Maxio API.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>The raw response body, when available (useful for diagnostics).</summary>
    public string? ResponseBody { get; }

    private static string BuildMessage(int statusCode, IReadOnlyList<string>? errors)
    {
        var detail = errors is { Count: > 0 } ? string.Join(" ", errors) : "no error details provided";
        return $"Maxio API request failed with status {statusCode}: {detail}";
    }
}
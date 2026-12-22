using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

/// <summary>
/// Thrown when the Maxio Billing API returns a non-success HTTP status.
/// Carries the upstream status code and any validation errors Maxio reported.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? path)
        : base(BuildMessage(statusCode, errors, path))
    {
        StatusCode = statusCode;
        Errors = errors;
        Path = path;
    }

    /// <summary>The HTTP status code returned by the Maxio API.</summary>
    public int StatusCode { get; }

    /// <summary>Validation/error messages reported by the Maxio API (when present).</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>Path of the failing request (useful for logging).</summary>
    public string? Path { get; }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors, string? path)
    {
        var detail = errors.Count > 0 ? string.Join(" ", errors) : "no error details provided";
        return $"Maxio API request failed ({statusCode}) on '{path}': {detail}";
    }
}
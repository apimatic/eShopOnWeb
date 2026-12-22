using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thrown when the Maxio API returns a non-success status code.
/// Carries the upstream status code and any validation errors Maxio reported.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message, IReadOnlyList<string>? errors = null)
        : base(BuildMessage(statusCode, message, errors))
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    private static string BuildMessage(int statusCode, string message, IReadOnlyList<string>? errors)
    {
        var detail = errors is { Count: > 0 } ? string.Join(" ", errors) : message;
        return $"Maxio API returned {statusCode}: {detail}";
    }
}
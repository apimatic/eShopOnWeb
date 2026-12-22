using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thrown when the Maxio API returns a non-success response. Carries the HTTP status
/// code and the error messages parsed from the Maxio error payload.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string? message, IReadOnlyList<string>? errors)
        : base(BuildMessage(statusCode, message, errors))
    {
        StatusCode = statusCode;
        Errors = errors ?? new List<string>();
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;

    private static string BuildMessage(HttpStatusCode statusCode, string? message, IReadOnlyList<string>? errors)
    {
        var detail = message;
        if (string.IsNullOrWhiteSpace(detail) && errors is { Count: > 0 })
        {
            detail = string.Join("; ", errors);
        }

        return $"Maxio API call failed with {(int)statusCode} {statusCode}: {detail}";
    }
}
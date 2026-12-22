using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Raised when the Maxio (Billing API) system returns an error response.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(
        HttpStatusCode statusCode,
        string? endpoint,
        IReadOnlyList<string>? errors = null,
        string? message = null,
        Exception? innerException = null)
        : base(message ?? DescribeError(statusCode, endpoint, errors), innerException)
    {
        StatusCode = statusCode;
        Endpoint = endpoint;
        Errors = errors ?? Array.Empty<string>();
    }

    /// <summary>The HTTP status code returned by the billing system.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>The API endpoint (relative path) that failed, when known.</summary>
    public string? Endpoint { get; }

    /// <summary>Error messages parsed from the billing system's response body.</summary>
    public IReadOnlyList<string> Errors { get; }

    private static string DescribeError(HttpStatusCode statusCode, string? endpoint, IReadOnlyList<string>? errors)
    {
        var detail = errors is { Count: > 0 } ? $" {errors[0]}" : string.Empty;
        var location = string.IsNullOrEmpty(endpoint) ? string.Empty : $" '{endpoint}'";
        return $"The billing system returned {(int)statusCode} for{location}.{detail}";
    }
}
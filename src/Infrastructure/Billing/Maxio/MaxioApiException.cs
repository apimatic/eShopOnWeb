using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Thrown when the Maxio API returns a non-success status code.
/// Carries the upstream HTTP status and any error messages parsed from the
/// response body (the spec's error models use an "errors" member containing
/// a list of strings, a map of field to messages, or a plain string).
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string operation, IReadOnlyList<string>? errors, string? responseBody)
        : base(BuildMessage(statusCode, operation, errors, responseBody))
    {
        StatusCode = statusCode;
        Operation = operation;
        Errors = errors ?? Array.Empty<string>();
        ResponseBody = responseBody;
    }

    public MaxioApiException(HttpStatusCode statusCode, string operation, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Operation = operation;
        Errors = Array.Empty<string>();
    }

    /// <summary>The HTTP status code returned by the Maxio API.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>The logical operation that failed (e.g. "createSubscription").</summary>
    public string Operation { get; }

    /// <summary>Error messages parsed from the Maxio error response, when available.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>The raw (truncated) response body, for diagnostics.</summary>
    public string? ResponseBody { get; }

    private static string BuildMessage(HttpStatusCode statusCode, string operation, IReadOnlyList<string>? errors, string? responseBody)
    {
        var message = $"Maxio API operation '{operation}' failed with HTTP {(int)statusCode} {statusCode}.";
        if (errors is { Count: > 0 })
        {
            message += " Errors: " + string.Join("; ", errors);
        }

        return message;
    }
}
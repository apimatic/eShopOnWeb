using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Thrown when the Maxio Advanced Billing API returns a non-success response.
/// <see cref="Errors"/> carries the messages parsed from the spec's error models
/// ({"errors": [...]} — array of strings or field-keyed map).
/// </summary>
public class MaxioApiException : Exception
{
    /// <summary>The HTTP status code returned by the Maxio API.</summary>
    public int HttpStatus { get; }

    /// <summary>The operation (spec operationId or method + path) that failed.</summary>
    public string Operation { get; }

    /// <summary>Error messages parsed from the response body, when present.</summary>
    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int httpStatus, string operation, IReadOnlyList<string>? errors = null, string? rawBody = null)
        : base(BuildMessage(httpStatus, operation, errors, rawBody))
    {
        HttpStatus = httpStatus;
        Operation = operation;
        Errors = errors ?? Array.Empty<string>();
    }

    private static string BuildMessage(int httpStatus, string operation, IReadOnlyList<string>? errors, string? rawBody)
    {
        var detail = errors is { Count: > 0 }
            ? string.Join("; ", errors)
            : !string.IsNullOrWhiteSpace(rawBody)
                ? Truncate(rawBody!, 500)
                : "no error details returned";

        return $"Maxio API call '{operation}' failed with HTTP {httpStatus}: {detail}";
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";
}
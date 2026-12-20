using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// A non-success response returned by the Maxio API. Deliberately carries no
/// request headers or credentials so that it is safe to log and to surface to callers.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(
        string operation,
        HttpStatusCode statusCode,
        IEnumerable<string>? errors = null,
        string? responseBody = null)
        : base(BuildMessage(operation, statusCode, errors, responseBody))
    {
        Operation = operation;
        StatusCode = statusCode;
        Errors = errors?.Where(e => !string.IsNullOrWhiteSpace(e)).ToArray() ?? Array.Empty<string>();
    }

    public string Operation { get; }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    private static string BuildMessage(
        string operation,
        HttpStatusCode statusCode,
        IEnumerable<string>? errors,
        string? responseBody)
    {
        var details = errors?.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e))
                      ?? responseBody;
        return string.IsNullOrWhiteSpace(details)
            ? $"Maxio {operation} failed with HTTP {(int)statusCode} ({statusCode})."
            : $"Maxio {operation} failed with HTTP {(int)statusCode} ({statusCode}): {details}";
    }
}

using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Thrown when the Maxio Billing API returns a non-success response. Carries the upstream
/// status code and error messages so callers can reconcile (e.g. HTTP 404 on a customer
/// lookup means "not found", HTTP 409 on a create means a duplicate submission token).
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? rawBody)
        : base(BuildMessage(statusCode, errors, rawBody))
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors, string? rawBody)
    {
        if (errors.Count > 0)
        {
            return $"Maxio API request failed with status {statusCode}: {string.Join("; ", errors)}";
        }

        var body = string.IsNullOrWhiteSpace(rawBody) ? "(empty response)" : rawBody;
        if (body.Length > 500)
        {
            body = body[..500] + "...";
        }

        return $"Maxio API request failed with status {statusCode}: {body}";
    }
}
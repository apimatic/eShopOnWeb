using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thrown when the Maxio Billing API returns a non-success response.
/// Carries the HTTP status code and the error messages extracted from the response body
/// so callers can react (e.g. treat 404 as "not found", 409/422 as "already exists").
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? requestBody = null)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
        RequestBody = requestBody;
    }

    public HttpStatusCode StatusCode { get; }

    public int StatusCodeInt => (int)StatusCode;

    public IReadOnlyList<string> Errors { get; }

    public string? RequestBody { get; }

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;

    public bool IsConflict => StatusCode == HttpStatusCode.Conflict;

    public bool IsUnprocessable => StatusCode == HttpStatusCode.UnprocessableEntity;

    public bool IsRateLimited => StatusCode == (HttpStatusCode)429;

    /// <summary>
    /// True when Maxio rejected the write because a unique value (typically a reference)
    /// is already taken — i.e. the record we were trying to create already exists.
    /// </summary>
    public bool IsDuplicateReference =>
        (IsConflict || IsUnprocessable) &&
        ContainsAny(Errors, "must be unique", "has already been taken", "DuplicatePrevention", "duplicate");

    /// <summary>
    /// True when Maxio reports there is no payment method on file for the balance due.
    /// Used to decide whether a subscription can be created without card capture.
    /// </summary>
    public bool IsNoPaymentMethodOnFile =>
        IsUnprocessable && ContainsAny(Errors, "no payment method", "payment method was on file", "no payment profile");

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors)
    {
        var detail = errors is { Count: > 0 } ? string.Join("; ", errors) : "no error details";
        return $"Maxio Billing API returned {(int)statusCode} {statusCode}: {detail}";
    }

    private static bool ContainsAny(IReadOnlyList<string> values, params string[] needles)
    {
        foreach (var value in values)
        {
            foreach (var needle in needles)
            {
                if (value.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
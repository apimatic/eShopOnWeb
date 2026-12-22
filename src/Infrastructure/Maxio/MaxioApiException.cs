using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A non-success response from the Maxio Billing API. Carries the HTTP status code and the
/// parsed error list so callers can map failures onto meaningful API responses.
/// </summary>
public class MaxioApiException : Exception
{
    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>
    /// The operation that failed (e.g. "create subscription"), for diagnostics.
    /// </summary>
    public string? Context { get; }

    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? context = null, string? message = null)
        : base(message ?? BuildMessage(statusCode, errors, context))
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
        Context = context;
    }

    private static string BuildMessage(int statusCode, IReadOnlyList<string>? errors, string? context)
    {
        var detail = errors is { Count: > 0 } ? string.Join(" | ", errors) : $"HTTP {statusCode}";
        return context is null
            ? $"Maxio API request failed: {detail}"
            : $"Maxio API request failed ({context}): {detail}";
    }
}

/// <summary>
/// Maxio rejected a POST/PUT as a duplicate submission: a request carrying the same
/// uniqueness token was already received within the 60-minute duplicate-prevention window.
/// The original request may or may not have succeeded — callers must reconcile by reading
/// the resource back, never by retrying blindly.
/// </summary>
public sealed class MaxioDuplicateSubmissionException : MaxioApiException
{
    public MaxioDuplicateSubmissionException(IReadOnlyList<string> errors, string? context = null)
        : base(409, errors, context,
            "Maxio rejected the request as a duplicate submission (the uniqueness token was already used within the last 60 minutes).")
    {
    }
}
using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A non-success response from the Maxio API. Maxio reports failures as
/// {"errors": ["message", ...]} with 4xx/5xx status codes (422 for validation,
/// 409 for duplicate-prevention tokens, 429 for abuse throttling).
/// </summary>
public class MaxioApiException : Exception
{
    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IEnumerable<string>? errors, string? message = null)
        : base(message ?? BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = (errors ?? Enumerable.Empty<string>()).ToList();
    }

    private static string BuildMessage(int statusCode, IEnumerable<string>? errors)
    {
        var detail = errors is null ? string.Empty : string.Join("; ", errors);
        return string.IsNullOrWhiteSpace(detail)
            ? $"The Maxio API returned HTTP {statusCode}."
            : $"The Maxio API returned HTTP {statusCode}: {detail}";
    }
}
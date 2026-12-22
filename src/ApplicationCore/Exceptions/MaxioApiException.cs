using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when the Maxio Billing API returns an error, or cannot be reached.
/// Carries the upstream HTTP status code and the error messages returned by Maxio so the
/// web layer can translate them into meaningful HTTP responses.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IEnumerable<string>? errors, string? message = null)
        : base(message ?? BuildMessage(statusCode, errors))
    {
        StatusCode = (int)statusCode;
        Errors = (errors ?? Enumerable.Empty<string>()).ToList();
    }

    public MaxioApiException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = (int)HttpStatusCode.BadGateway;
        Errors = new List<string> { message };
    }

    /// <summary>
    /// HTTP status code returned by the Maxio API (0 when the request never completed).
    /// </summary>
    public int StatusCode { get; }

    /// <summary>
    /// Error messages returned by the Maxio API, when any.
    /// </summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>
    /// True when Maxio rejected the request as a duplicate submission (HTTP 409), meaning an
    /// earlier request carrying the same uniqueness token was already received.
    /// </summary>
    public bool IsDuplicateSubmission => StatusCode == (int)HttpStatusCode.Conflict;

    /// <summary>
    /// True when Maxio refused to create a subscription because no payment method is on file.
    /// Used to fall back to invoice (remittance) collection on sandboxes that do not accept
    /// cardless automatic billing.
    /// </summary>
    public bool IsMissingPaymentMethod =>
        Errors.Any(e => e.Contains("payment method", StringComparison.OrdinalIgnoreCase) ||
                        e.Contains("payment profile", StringComparison.OrdinalIgnoreCase));

    private static string BuildMessage(HttpStatusCode statusCode, IEnumerable<string>? errors)
    {
        var details = errors is null ? string.Empty : string.Join("; ", errors);
        return string.IsNullOrEmpty(details)
            ? $"The Maxio Billing API returned {(int)statusCode} ({statusCode})."
            : $"The Maxio Billing API returned {(int)statusCode} ({statusCode}): {details}";
    }
}
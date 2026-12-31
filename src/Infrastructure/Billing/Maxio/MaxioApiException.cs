using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A Maxio API call did not succeed. A null <see cref="StatusCode"/> means no usable response was received.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode? statusCode, IReadOnlyList<string> errors, Exception? innerException = null)
        : base($"Maxio API call failed ({(statusCode is null ? "no response" : (int)statusCode)}): {string.Join("; ", errors)}", innerException)
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public HttpStatusCode? StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>Timeouts, connection failures and server errors. A write that failed this way may still have been applied.</summary>
    public bool IsTransient => StatusCode is null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError;

    /// <summary>The record's reference already exists, i.e. an earlier or concurrent request created it.</summary>
    public bool IsReferenceTaken => StatusCode == HttpStatusCode.UnprocessableEntity
        && Errors.Any(e => e.Contains("reference", StringComparison.OrdinalIgnoreCase)
                           && (e.Contains("taken", StringComparison.OrdinalIgnoreCase) || e.Contains("unique", StringComparison.OrdinalIgnoreCase)));
}

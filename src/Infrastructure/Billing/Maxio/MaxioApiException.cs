using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

internal class MaxioApiException : Exception
{
    public MaxioApiException(string message, HttpStatusCode? statusCode = null, IReadOnlyList<string>? errors = null,
        TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
        RetryAfter = retryAfter;
    }

    /// <summary>Null when no response was received.</summary>
    public HttpStatusCode? StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public TimeSpan? RetryAfter { get; }

    public bool IsValidationError => StatusCode == HttpStatusCode.UnprocessableEntity;

    /// <summary>
    /// Another record already holds the reference we sent, e.g. "Reference: must be unique - that value has been taken."
    /// </summary>
    public bool IsReferenceTaken =>
        IsValidationError && Errors.Any(e => e.StartsWith("Reference", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A write may or may not have been applied: there was no response, or the server failed while handling it.
    /// </summary>
    public bool IsOutcomeUnknown => StatusCode is null or HttpStatusCode.RequestTimeout || (int)StatusCode >= 500;
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// A non-success response from the Maxio API. Keeps the status code and the API error
/// messages so callers can distinguish "not found", "duplicate submission" and
/// "validation failed" without parsing response text themselves.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, TimeSpan? retryAfter = null)
        : base($"Maxio API returned {(int)statusCode} {statusCode}: {string.Join(" | ", errors)}")
    {
        StatusCode = statusCode;
        Errors = errors;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public TimeSpan? RetryAfter { get; }

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;

    /// <summary>409 DuplicatePrevention::DuplicateSubmissionError, per the Maxio duplicate-prevention docs.</summary>
    public bool IsDuplicateSubmission =>
        StatusCode == HttpStatusCode.Conflict &&
        Errors.Any(e => e.Contains("duplicate", StringComparison.OrdinalIgnoreCase));

    public bool IsConflictOrValidation =>
        StatusCode == HttpStatusCode.Conflict || StatusCode == HttpStatusCode.UnprocessableEntity;
}

using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A Maxio call did not succeed. <see cref="StatusCode"/> is null when no response was received.
/// </summary>
internal class MaxioApiException : Exception
{
    public MaxioApiException(string message, HttpStatusCode? statusCode, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode? StatusCode { get; }
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Maxio validated the request and refused it, so nothing was changed.</summary>
    public bool IsRejection => StatusCode == HttpStatusCode.UnprocessableEntity;

    /// <summary>The request may or may not have taken effect: it timed out, the connection broke, or Maxio failed.</summary>
    public bool IsOutcomeUnknown => StatusCode is null || (int)StatusCode >= 500;

    public bool IsThrottled => StatusCode == HttpStatusCode.TooManyRequests;
}

using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>What went wrong, from the caller's point of view. Mapped to an HTTP status in one place.</summary>
public enum BillingFailure
{
    /// <summary>The caller sent something invalid (e.g. a plan that is not offered). 400.</summary>
    InvalidRequest,

    /// <summary>The caller's identity could not be resolved to an eShopOnWeb user. 401.</summary>
    UnknownUser,

    /// <summary>The same request is already being processed. 409 + Retry-After.</summary>
    InProgress,

    /// <summary>The request conflicts with the shopper's current state (e.g. already on another plan). 409.</summary>
    Conflict,

    /// <summary>Maxio refused the request for a reason the caller can act on. 422.</summary>
    Rejected,

    /// <summary>
    /// A write may or may not have reached Maxio and could not be confirmed yet. Retrying is safe:
    /// the next request re-reads Maxio before anything is re-sent. 503 + Retry-After.
    /// </summary>
    OutcomeUnknown,

    /// <summary>Maxio is unreachable, timing out, throttling or failing. 503 + Retry-After.</summary>
    Unavailable,

    /// <summary>
    /// Our side is wrong (credentials rejected, unreadable response, misconfiguration) — the caller did
    /// nothing wrong and cannot fix it. 502.
    /// </summary>
    ProviderFault,
}

/// <summary>
/// The single error type the billing boundary raises. Its <see cref="Exception.Message"/> is caller-safe
/// (no SDK type names, URLs or provider bodies carrying personal data); details stay in the logs.
/// </summary>
public class BillingException : Exception
{
    public BillingException(
        BillingFailure failure,
        string message,
        Exception? innerException = null,
        HttpStatusCode? providerStatus = null,
        IReadOnlyList<string>? details = null,
        TimeSpan? retryAfter = null)
        : base(message, innerException)
    {
        Failure = failure;
        ProviderStatus = providerStatus;
        Details = details ?? Array.Empty<string>();
        RetryAfter = retryAfter;
    }

    public BillingFailure Failure { get; }

    /// <summary>The HTTP status Maxio answered with, when it answered at all.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>Caller-safe detail lines (e.g. Maxio's validation messages for a subscription).</summary>
    public IReadOnlyList<string> Details { get; }

    public TimeSpan? RetryAfter { get; }

    public HttpStatusCode HttpStatus => Failure switch
    {
        BillingFailure.InvalidRequest => HttpStatusCode.BadRequest,
        BillingFailure.UnknownUser => HttpStatusCode.Unauthorized,
        BillingFailure.InProgress => HttpStatusCode.Conflict,
        BillingFailure.Conflict => HttpStatusCode.Conflict,
        BillingFailure.Rejected => HttpStatusCode.UnprocessableEntity,
        BillingFailure.OutcomeUnknown => HttpStatusCode.ServiceUnavailable,
        BillingFailure.Unavailable => HttpStatusCode.ServiceUnavailable,
        _ => HttpStatusCode.BadGateway,
    };
}

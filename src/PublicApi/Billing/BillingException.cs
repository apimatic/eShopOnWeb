using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>What kind of failure a billing call ended in — decides the caller-facing HTTP status.</summary>
public enum BillingErrorKind
{
    /// <summary>The caller sent something invalid (e.g. a plan handle this shop does not offer).</summary>
    InvalidRequest,
    /// <summary>The caller is not known to the identity store.</summary>
    Unauthorized,
    /// <summary>The subscription does not exist or does not belong to the caller.</summary>
    NotFound,
    /// <summary>The request conflicts with the subscription's current state (e.g. switching a canceled subscription).</summary>
    Conflict,
    /// <summary>Maxio refused the request for a reason the caller can act on (422 and other caller-side 4xx).</summary>
    Rejected,
    /// <summary>Maxio is throttling this shop.</summary>
    RateLimited,
    /// <summary>Maxio is unreachable, answered 5xx, rejected our credentials or returned an unreadable answer.</summary>
    ProviderUnavailable,
    /// <summary>Maxio did not answer in time.</summary>
    ProviderTimeout,
}

/// <summary>
/// The single failure type the billing layer raises. It carries only caller-safe text — never an SDK
/// exception message, URL or type name — and is mapped to an HTTP status in one place
/// (<see cref="Middleware.ExceptionMiddleware"/>).
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, IReadOnlyList<string>? providerErrors = null,
        HttpStatusCode? providerStatus = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
        ProviderStatus = providerStatus;
    }

    public BillingErrorKind Kind { get; }

    /// <summary>Error strings Maxio returned in its error body (safe to show: they describe the refusal).</summary>
    public IReadOnlyList<string> ProviderErrors { get; }

    /// <summary>The HTTP status Maxio answered with, when it answered.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    public int HttpStatus => Kind switch
    {
        BillingErrorKind.InvalidRequest => 400,
        BillingErrorKind.Unauthorized => 401,
        BillingErrorKind.NotFound => 404,
        BillingErrorKind.Conflict => 409,
        BillingErrorKind.Rejected => 422,
        BillingErrorKind.RateLimited => 503,
        BillingErrorKind.ProviderTimeout => 504,
        _ => 502,
    };
}

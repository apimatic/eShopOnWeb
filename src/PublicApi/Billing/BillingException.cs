using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum BillingFailureKind
{
    /// <summary>The billing provider refused the request; the caller can act on it (4xx).</summary>
    Rejected,

    /// <summary>
    /// Our own credentials/configuration are wrong (provider 401/403, unknown product family).
    /// The caller did nothing wrong and cannot fix it.
    /// </summary>
    Misconfigured,

    /// <summary>The provider is unreachable, overloaded, timed out or answered 5xx; nothing was written.</summary>
    Unavailable,

    /// <summary>
    /// A write may or may not have landed at the provider. Raised by the gateway for writes only;
    /// the subscription service settles it before anything reaches the caller.
    /// </summary>
    OutcomeUnknown,
}

/// <summary>
/// The single failure type that leaves the billing gateway. <see cref="Exception.Message"/> is always
/// caller-safe: it never carries SDK type names, URLs or credentials.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailureKind kind, string message, HttpStatusCode? providerStatus = null,
        IReadOnlyList<string>? details = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
        Details = details ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The HTTP status Maxio answered with, when it answered at all.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>Provider validation messages that are safe to show the caller (e.g. Maxio's <c>errors</c> list).</summary>
    public IReadOnlyList<string> Details { get; }

    /// <summary>The status this API answers its own caller with.</summary>
    public HttpStatusCode ResponseStatus => Kind switch
    {
        BillingFailureKind.Rejected when ProviderStatus is { } s && (int)s is >= 400 and < 500 && s != HttpStatusCode.TooManyRequests => s,
        BillingFailureKind.Rejected => HttpStatusCode.BadRequest,
        BillingFailureKind.Misconfigured => HttpStatusCode.BadGateway,
        _ => HttpStatusCode.ServiceUnavailable,
    };
}

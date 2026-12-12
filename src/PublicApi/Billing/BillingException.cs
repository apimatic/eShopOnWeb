using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum BillingErrorKind
{
    /// <summary>The caller sent something this application will not forward (e.g. an unknown plan).</summary>
    InvalidRequest,

    /// <summary>Maxio rejected the request on its merits (validation); the caller can act on it.</summary>
    Rejected,

    /// <summary>The same operation is already in flight for this caller.</summary>
    Conflict,

    /// <summary>Maxio could not be reached, answered with a server error, refused our credentials, or throttled us.</summary>
    Unavailable,

    /// <summary>The request budget or a per-attempt timeout elapsed.</summary>
    Timeout,
}

/// <summary>
/// The single failure type the billing layer raises. It carries only caller-safe text; the SDK exception
/// (with URLs and type names) is kept as <see cref="Exception.InnerException"/> for logs only.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(
        BillingErrorKind kind,
        string message,
        Exception? innerException = null,
        HttpStatusCode? providerStatus = null,
        IReadOnlyList<string>? errors = null,
        bool outcomeUnknown = false)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
        Errors = errors ?? Array.Empty<string>();
        OutcomeUnknown = outcomeUnknown;
    }

    public BillingErrorKind Kind { get; }

    /// <summary>The HTTP status Maxio answered with, when it answered at all.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>Maxio's validation messages (safe to show the shopper).</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>True when a write may have landed at Maxio even though no usable answer came back.</summary>
    public bool OutcomeUnknown { get; }

    /// <summary>The status this API answers with.</summary>
    public int HttpStatus => Kind switch
    {
        BillingErrorKind.InvalidRequest => StatusCodes.Status400BadRequest,
        BillingErrorKind.Rejected => StatusCodes.Status422UnprocessableEntity,
        BillingErrorKind.Conflict => StatusCodes.Status409Conflict,
        BillingErrorKind.Timeout => StatusCodes.Status504GatewayTimeout,
        BillingErrorKind.Unavailable when ProviderStatus == HttpStatusCode.TooManyRequests => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status502BadGateway,
    };
}

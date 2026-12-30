using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>What kind of failure a billing operation ended in; decides the HTTP status the caller sees.</summary>
public enum BillingFailure
{
    /// <summary>The caller sent something invalid (e.g. a plan handle this shop does not offer). 400.</summary>
    InvalidRequest,
    /// <summary>The caller referenced something they do not own or that does not exist. 404.</summary>
    NotFound,
    /// <summary>The request conflicts with the current state (e.g. switching a canceled subscription). 409.</summary>
    Conflict,
    /// <summary>Maxio refused the request for a business reason the caller can act on. 422.</summary>
    Rejected,
    /// <summary>Maxio is unreachable, slow, throttling or failing; nothing was changed. 503.</summary>
    ProviderUnavailable,
    /// <summary>A write was sent but its outcome could not be confirmed. 504.</summary>
    OutcomeUnknown,
    /// <summary>Our integration is misconfigured or Maxio answered with something we cannot process. 502.</summary>
    ProviderError,
}

/// <summary>
/// The single failure type the billing layer raises. Its message and <see cref="Errors"/> are safe to show
/// to the caller: they never carry SDK type names, URLs or credentials.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Errors = errors ?? Array.Empty<string>();
    }

    public BillingFailure Failure { get; }

    /// <summary>Provider-supplied reasons (e.g. Maxio's 422 error strings), when there are any.</summary>
    public IReadOnlyList<string> Errors { get; }

    public int HttpStatusCode => Failure switch
    {
        BillingFailure.InvalidRequest => 400,
        BillingFailure.NotFound => 404,
        BillingFailure.Conflict => 409,
        BillingFailure.Rejected => 422,
        BillingFailure.ProviderUnavailable => 503,
        BillingFailure.OutcomeUnknown => 504,
        _ => 502,
    };
}

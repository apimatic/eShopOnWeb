using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>What went wrong, from the caller's point of view.</summary>
public enum SubscriptionBillingErrorKind
{
    /// <summary>The request is invalid (e.g. a plan that is not offered). HTTP 400.</summary>
    InvalidRequest,

    /// <summary>The subscription does not exist or does not belong to the caller. HTTP 404.</summary>
    NotFound,

    /// <summary>The subscription is in a state that does not allow the operation. HTTP 409.</summary>
    Conflict,

    /// <summary>The billing system refused the request; <see cref="SubscriptionBillingException.ProviderErrors"/> says why. HTTP 422.</summary>
    Rejected,

    /// <summary>The billing system failed, answered with something unreadable, or our integration is misconfigured. HTTP 502.</summary>
    ProviderFailure,

    /// <summary>The billing system could not be reached, timed out or is throttling us; nothing was changed. HTTP 503.</summary>
    ProviderUnavailable,

    /// <summary>A write was sent but its outcome could not be confirmed. HTTP 503; check the subscription list before retrying.</summary>
    OutcomeUnknown,
}

/// <summary>
/// The single failure type of <see cref="Interfaces.ISubscriptionBillingService"/>. <see cref="Exception.Message"/> is
/// always safe to show to the caller: it never carries SDK type names, URLs or credentials.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(
        SubscriptionBillingErrorKind kind,
        string message,
        IReadOnlyList<string>? providerErrors = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    public SubscriptionBillingErrorKind Kind { get; }

    /// <summary>The billing system's own error strings for a <see cref="SubscriptionBillingErrorKind.Rejected"/> request.</summary>
    public IReadOnlyList<string> ProviderErrors { get; }

    /// <summary>The HTTP status this failure maps to at the API boundary.</summary>
    public int HttpStatusCode => Kind switch
    {
        SubscriptionBillingErrorKind.InvalidRequest => 400,
        SubscriptionBillingErrorKind.NotFound => 404,
        SubscriptionBillingErrorKind.Conflict => 409,
        SubscriptionBillingErrorKind.Rejected => 422,
        SubscriptionBillingErrorKind.ProviderFailure => 502,
        SubscriptionBillingErrorKind.ProviderUnavailable => 503,
        SubscriptionBillingErrorKind.OutcomeUnknown => 503,
        _ => 500,
    };
}

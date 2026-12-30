using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum BillingFailureKind
{
    /// <summary>The caller sent something invalid (e.g. a plan this shop does not offer). → 400</summary>
    InvalidRequest,
    /// <summary>The subscription does not exist or does not belong to the caller. → 404</summary>
    NotFound,
    /// <summary>The request conflicts with the subscription's current state. → 409</summary>
    Conflict,
    /// <summary>The billing provider refused the request for a business reason the caller can act on. → 422</summary>
    Rejected,
    /// <summary>The billing provider is unavailable, misconfigured, throttling us or answered unreadably. → 503</summary>
    ProviderUnavailable,
    /// <summary>A write may or may not have taken effect and a follow-up read could not confirm it. → 503</summary>
    OutcomeUnknown,
}

/// <summary>
/// The one failure type the billing layer raises. <see cref="Exception.Message"/> is always safe to show to the
/// caller: it never carries SDK type names, URLs or credentials.
/// </summary>
public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(BillingFailureKind kind, string message, IReadOnlyList<string>? details = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Details = details ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>Provider-supplied, caller-actionable reasons (e.g. Maxio's validation messages on a 422).</summary>
    public IReadOnlyList<string> Details { get; }

    public int HttpStatusCode => Kind switch
    {
        BillingFailureKind.InvalidRequest => 400,
        BillingFailureKind.NotFound => 404,
        BillingFailureKind.Conflict => 409,
        BillingFailureKind.Rejected => 422,
        _ => 503,
    };
}

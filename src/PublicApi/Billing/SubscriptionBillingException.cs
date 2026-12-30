using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum BillingFailureKind
{
    /// <summary>The caller sent something invalid (unknown plan, missing field). → 400</summary>
    InvalidRequest,

    /// <summary>The subscription does not exist or is not the caller's. → 404</summary>
    NotFound,

    /// <summary>The request conflicts with the subscription's current state (e.g. switching a canceled one). → 409</summary>
    Conflict,

    /// <summary>The billing provider refused the request for a business reason. → 422</summary>
    Rejected,

    /// <summary>The billing provider is unreachable, throttling, failing, or misconfigured on our side. → 503</summary>
    Unavailable,

    /// <summary>The result could not be confirmed (e.g. a page cap was hit). → 503</summary>
    Indeterminate,
}

/// <summary>
/// The single failure type of <see cref="ISubscriptionBillingService"/>. <see cref="Exception.Message"/> is
/// always safe to show to the caller; provider detail stays in <see cref="Exception.InnerException"/>.
/// </summary>
public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(BillingFailureKind kind, string message, Exception? innerException = null,
        IReadOnlyList<string>? providerErrors = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>Business-level error messages returned by the provider (safe to show; never contain secrets).</summary>
    public IReadOnlyList<string> ProviderErrors { get; }

    public int HttpStatusCode => Kind switch
    {
        BillingFailureKind.InvalidRequest => 400,
        BillingFailureKind.NotFound => 404,
        BillingFailureKind.Conflict => 409,
        BillingFailureKind.Rejected => 422,
        _ => 503,
    };
}

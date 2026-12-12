using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A recurring plan offered for subscription (a non-archived product of the configured family).</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequiresPaymentMethod);

/// <summary>
/// The plans of the configured product family. <see cref="IsComplete"/> is false when the read stopped at its
/// page cap, so <see cref="Plans"/> may be missing entries.
/// </summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

/// <summary>A subscription as recorded by the billing provider (the system of record).</summary>
public sealed record SubscriptionSummary(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt);

/// <summary>Outcome of a subscribe request: the subscription, and whether this request created it.</summary>
public sealed record SubscribeResult(SubscriptionSummary Subscription, bool Created);

/// <summary>
/// The caller's subscriptions. <see cref="IsComplete"/> is false when the read stopped at its page cap.
/// </summary>
public sealed record SubscriptionList(IReadOnlyList<SubscriptionSummary> Subscriptions, bool IsComplete);

/// <summary>What the billing failure means for the caller.</summary>
public enum BillingErrorKind
{
    /// <summary>The caller asked for something invalid (e.g. a plan that is not offered).</summary>
    InvalidRequest,

    /// <summary>The request conflicts with the caller's existing subscription state.</summary>
    Conflict,

    /// <summary>The provider refused the request with a validation error (details are in <see cref="BillingException.ProviderErrors"/>).</summary>
    ProviderRejected,

    /// <summary>The provider could not be used: credentials, quota, configuration, or a provider-side error.</summary>
    ProviderUnavailable,

    /// <summary>
    /// The provider did not answer in time or the connection dropped; for a write the outcome is unknown and the
    /// same request can be repeated safely (it converges on the provider's record).
    /// </summary>
    ProviderTimeout,
}

/// <summary>
/// The single failure type the billing layer raises. Carries a caller-safe message only; the SDK exception
/// (with URLs and type names) stays in <see cref="Exception.InnerException"/> for logs.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, int? providerStatus = null,
        IReadOnlyList<string>? providerErrors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    public BillingErrorKind Kind { get; }

    /// <summary>The HTTP status the provider answered with, when it answered.</summary>
    public int? ProviderStatus { get; }

    /// <summary>Validation messages returned by the provider, when it sent any.</summary>
    public IReadOnlyList<string> ProviderErrors { get; }
}

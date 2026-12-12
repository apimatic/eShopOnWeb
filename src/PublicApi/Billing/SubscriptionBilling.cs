using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A recurring plan the store offers (a product in the configured billing product family).</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The offered plans. <see cref="Truncated"/> is true when the page cap stopped the walk early.</summary>
public sealed record OfferedPlans(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as held by the billing system of record.</summary>
public sealed record SubscriptionSummary(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt);

/// <summary>Outcome of a subscribe request. <see cref="Created"/> is false when an earlier identical request already enrolled the shopper.</summary>
public sealed record SubscribeOutcome(SubscriptionSummary Subscription, bool Created);

/// <summary>The eShopOnWeb shopper as the billing system sees them.</summary>
/// <param name="UserKey">Stable identifier of the shopper (their login name); the billing customer's reference is derived from it.</param>
public sealed record BillingShopper(string UserKey, string Email, string FirstName, string LastName);

public interface ISubscriptionBillingService
{
    /// <summary>The plans the store currently offers. The same set gates <see cref="SubscribeAsync"/>.</summary>
    Task<OfferedPlans> GetOfferedPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a billing customer exists for the shopper and enrolls them in the plan.
    /// Idempotent per shopper + plan: repeats, races and retried requests all return the one subscription.
    /// </summary>
    Task<SubscribeOutcome> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken);

    /// <summary>The shopper's subscriptions. Never creates a billing customer.</summary>
    Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(string userKey, CancellationToken cancellationToken);
}

public enum BillingFailureKind
{
    /// <summary>The requested plan is not one the store offers.</summary>
    PlanNotOffered,

    /// <summary>The billing provider refused the request for a reason the shopper/caller can act on.</summary>
    Rejected,

    /// <summary>The billing provider is unreachable, failing, rate-limiting us, or misconfigured on our side.</summary>
    Unavailable,

    /// <summary>A write may or may not have been applied and could not be confirmed. Repeating the same request is safe.</summary>
    OutcomeUnknown,
}

/// <summary>
/// The single failure type the billing layer raises. Its message is caller-safe: it never carries
/// SDK exception text, URLs, or credentials. The SDK exception, when there is one, is the inner exception.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingFailureKind kind, string message, IReadOnlyList<string>? details = null,
        int? providerStatus = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Details = details ?? Array.Empty<string>();
        ProviderStatus = providerStatus;
    }

    public BillingFailureKind Kind { get; }

    /// <summary>Provider-supplied validation messages that are safe to show the caller (Rejected only).</summary>
    public IReadOnlyList<string> Details { get; }

    /// <summary>The provider's HTTP status, when the provider answered.</summary>
    public int? ProviderStatus { get; }
}

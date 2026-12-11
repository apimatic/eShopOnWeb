using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing, backed by the billing system of record (Maxio Advanced Billing).
/// All failures surface as <see cref="BillingException"/> subtypes; caller cancellation propagates unwrapped.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Plans currently offered (non-archived products of the configured product family).</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="customer"/> and subscribes it to the plan
    /// <paramref name="planHandle"/>. Idempotent per (customer, plan): a repeat returns the existing subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken);

    /// <summary>The caller's subscriptions; empty when no billing customer exists yet.</summary>
    Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string customerReference, CancellationToken cancellationToken);
}

/// <summary>The eShop user as the billing system should know them. <see cref="Reference"/> is the stable key.</summary>
public sealed record BillingCustomer(string Reference, string Email, string FirstName, string LastName);

public sealed record SubscriptionPlan(
    int? Id,
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <param name="Truncated">True when the listing stopped at the page cap before the provider's last page — the list may be incomplete.</param>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

public sealed record SubscriptionDetails(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    string? Reference,
    string? PaymentCollectionMethod);

/// <param name="Created">True when this request created the subscription; false when an existing one (same customer + plan) was returned.</param>
public sealed record SubscribeResult(SubscriptionDetails Subscription, bool Created);

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The eShopOnWeb user as the billing system sees them.</summary>
/// <param name="Reference">Stable, unique id of the user (the Identity user id); the Maxio customer reference.</param>
public sealed record BillingCustomer(string Reference, string Email, string FirstName, string LastName);

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    decimal? Price,
    int? Interval,
    string? IntervalUnit);

/// <param name="IsComplete">False when the plan listing hit its page cap, so more plans may exist.</param>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

public sealed record SubscriptionSummary(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? Currency,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt);

/// <param name="Created">True when this call created the subscription; false when an existing live
/// subscription to the same plan answered the request (a repeat).</param>
public sealed record SubscribeResult(SubscriptionSummary Subscription, bool Created);

/// <summary>
/// Recurring-subscription billing, with Maxio Advanced Billing as the system of record. Every failure is
/// raised as <see cref="BillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken);

    Task<SubscriptionSummary> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string planHandle, CancellationToken cancellationToken);

    Task<SubscriptionSummary> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken);
}

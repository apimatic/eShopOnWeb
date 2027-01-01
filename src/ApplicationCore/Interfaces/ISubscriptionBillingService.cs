using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>The shopper on whose behalf a subscription operation runs (resolved from the JWT).</summary>
public record SubscriberIdentity(string UserId, string? Email);

public record SubscriptionPlan(
    string Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

public record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

public record SubscriptionSummary(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt);

/// <summary>Result of a subscribe: <see cref="Created"/> is false when the shopper already held the plan.</summary>
public record SubscribeResult(SubscriptionSummary Subscription, bool Created);

/// <summary>
/// Recurring-subscription billing; the billing system is the system of record.
/// All failures surface as <see cref="Exceptions.SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeResult> SubscribeAsync(SubscriberIdentity subscriber, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(SubscriberIdentity subscriber, CancellationToken cancellationToken);
    Task<SubscriptionSummary> SwitchPlanAsync(SubscriberIdentity subscriber, int subscriptionId, string planHandle, CancellationToken cancellationToken);
    Task<SubscriptionSummary> CancelAsync(SubscriberIdentity subscriber, int subscriptionId, CancellationToken cancellationToken);
}

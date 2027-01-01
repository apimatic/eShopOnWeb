using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>The authenticated shopper a billing operation acts for.</summary>
/// <param name="UserId">Stable eShopOnWeb user id; stored as the billing customer's reference.</param>
public record SubscriberIdentity(string UserId, string UserName, string Email);

public record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

/// <summary>The plans on offer. <see cref="IsComplete"/> is false when the list was cut short.</summary>
public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

public record SubscriptionView(
    int Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    decimal Price,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public interface ISubscriptionService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionView> SubscribeAsync(SubscriberIdentity who, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionView>> ListSubscriptionsAsync(SubscriberIdentity who, CancellationToken ct);
    Task<SubscriptionView> SwitchPlanAsync(SubscriberIdentity who, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionView> CancelAsync(SubscriberIdentity who, int subscriptionId, CancellationToken ct);
}

using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A subscription as the billing provider (the system of record) reports it.
/// </summary>
public record BillingSubscription(
    int Id,
    string? Reference,
    string? State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingDate,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt)
{
    public decimal? Price => PriceInCents / 100m;

    /// <summary>
    /// Whether this subscription still occupies its plan. Only states that are positively known to be
    /// over count as dead, so an unknown state never leads to a second subscription.
    /// </summary>
    public bool IsLive => IsLiveState(State);

    public bool IsLiveFor(string planHandle) =>
        IsLive && string.Equals(PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);

    public static bool IsLiveState(string? state) =>
        state is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");
}

public record SubscribeResult(BillingSubscription Subscription, bool Created);

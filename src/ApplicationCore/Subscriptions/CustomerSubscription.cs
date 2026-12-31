using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as reported by the billing system.
/// </summary>
/// <param name="State">The billing system's state name, e.g. <c>active</c> or <c>canceled</c>.</param>
/// <param name="NextBillingDate">When the next charge is due; null once the subscription has ended.</param>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    /// <summary>
    /// True while the subscription still occupies its plan, so subscribing again would double-bill.
    /// </summary>
    public bool IsLive => !SubscriptionStates.HasEnded(State);
}

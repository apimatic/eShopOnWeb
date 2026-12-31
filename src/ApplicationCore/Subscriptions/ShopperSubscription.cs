using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A shopper's enrolment in a plan, as the billing provider reports it.</summary>
/// <param name="State">The provider's own name for the state, for example "active" or "past_due".</param>
/// <param name="IsCurrent">
/// False only once the subscription has ended for good. Paused, on-hold and past-due subscriptions are
/// still current: they can resume billing, so they block a second subscription to the same plan.
/// </param>
public record ShopperSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    bool IsCurrent,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    bool CancelAtEndOfPeriod) : IBillingRecord;

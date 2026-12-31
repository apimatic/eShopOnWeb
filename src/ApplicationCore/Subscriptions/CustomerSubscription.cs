using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as recorded by the billing system.
/// </summary>
/// <param name="IsCatalogPlan">True when the plan belongs to the product family this shop sells.</param>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    bool IsCatalogPlan,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    // Every other state (including on_hold, suspended and past_due) can still come back to life,
    // so it must block a second subscription to the same plan.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool HasEnded => _endedStates.Contains(State);
}

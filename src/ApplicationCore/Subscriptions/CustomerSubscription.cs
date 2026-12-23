using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A subscription held by a billing customer.</summary>
/// <param name="State">The billing system's state name, e.g. <c>active</c> or <c>canceled</c>.</param>
/// <param name="InCatalog">Whether the subscribed plan belongs to the catalog this store sells.</param>
public record CustomerSubscription(
    long Id,
    long CustomerId,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    bool InCatalog,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt)
{
    // States from which a subscription never bills again. Anything else (including states added
    // to the billing system later) is treated as current, so it can never be duplicated.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool IsEnded => EndedStates.Contains(State);
}

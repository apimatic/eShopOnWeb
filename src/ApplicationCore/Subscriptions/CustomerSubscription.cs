using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record CustomerSubscription(
    int? Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    // Only these states free the shopper to sign up again. Anything else, including a state this
    // application does not know about, counts as an existing subscription.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool IsLive => State is null || !EndedStates.Contains(State);
}

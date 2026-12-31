using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A shopper's subscription as reported by the billing system, which is the system of record.
/// </summary>
public record CustomerSubscription(
    int Id,
    string? State,
    string? ProductHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    // States from which a subscription will not come back. Anything else (including a state this
    // application does not know about) counts as "already subscribed" so a second one is not created.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public bool IsLive => State is null || !EndedStates.Contains(State);
}

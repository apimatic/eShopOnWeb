using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as recorded by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt)
{
    // States after which the subscription never bills again on its own. Anything else,
    // including states added later by the billing system, counts as still held so that
    // we never create a second subscription next to it.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool HasEnded => EndedStates.Contains(State);

    public DateTimeOffset? NextBillingAt => HasEnded ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

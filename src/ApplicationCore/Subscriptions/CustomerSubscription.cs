using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as reported by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    // States after which the shopper no longer holds the subscription and may sign up again.
    // Anything else (including states that may be added later) counts as held, so that we never
    // create a second subscription by mistake.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public bool HasEnded => EndedStates.Contains(State);

    /// <summary>
    /// When the shopper will next be billed; null once the subscription has ended.
    /// </summary>
    public DateTimeOffset? NextBillingAt => HasEnded ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

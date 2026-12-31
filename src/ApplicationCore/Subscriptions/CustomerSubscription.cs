using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription, as recorded by the billing system.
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
    DateTimeOffset? CreatedAt,
    string? PaymentCollectionMethod,
    string? Reference)
{
    // States after which the subscription is over and the shopper may sign up again.
    // Everything else (including past_due, on_hold, unpaid...) still counts as subscribed.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool IsLive => !EndedStates.Contains(State);

    public DateTimeOffset? NextBillingAt => IsLive ? NextAssessmentAt ?? CurrentPeriodEndsAt : null;
}

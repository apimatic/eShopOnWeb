using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's enrollment in a plan, as recorded by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    long CustomerId,
    string? Reference,
    string State,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt)
{
    // End-of-life states from which a shopper may sign up again. Every other state
    // (including problem states such as past_due or on_hold) still counts as subscribed.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool IsLive => !EndedStates.Contains(State);

    public DateTimeOffset? NextBillingAt => IsLive ? NextAssessmentAt ?? CurrentPeriodEndsAt : null;
}

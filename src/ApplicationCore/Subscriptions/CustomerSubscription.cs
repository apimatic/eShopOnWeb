using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as recorded by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    long CustomerId,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    string? ProductFamilyHandle,
    string State,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset CreatedAt)
{
    /// <summary>
    /// True once the subscription is over for good, so the shopper may sign up to the plan again.
    /// Problem and paused states (past_due, unpaid, on_hold, ...) still count as subscribed: creating a
    /// second subscription next to them would bill the shopper twice.
    /// </summary>
    public bool IsEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";
}

using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription as recorded by the billing system, which is the system of record.
/// </summary>
public record CustomerSubscription
{
    public required long Id { get; init; }
    public required long CustomerId { get; init; }
    public required string State { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public long BalanceInCents { get; init; }

    /// <summary>
    /// True once the subscription has finished for good, so the same plan may be subscribed to again.
    /// Every other state (including problem and on-hold states) still represents an existing subscription.
    /// </summary>
    public bool IsEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>
    /// When the billing system will next attempt to bill; null if no further billing is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingAt =>
        IsEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

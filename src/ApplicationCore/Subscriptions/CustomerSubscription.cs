using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription, as reported by the billing system.
/// </summary>
public record CustomerSubscription
{
    public int Id { get; init; }
    public string? Reference { get; init; }
    public string State { get; init; } = string.Empty;
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>
    /// True once the subscription has reached a state it cannot bill from again, so the shopper
    /// may sign up for the same plan anew. Problem states (past_due, unpaid, on_hold, ...) are
    /// deliberately not included: the subscription still exists and must not be duplicated.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>
    /// The date of the next charge, or null when no charge is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod || State is "on_hold" ? null : NextAssessmentAt;
}

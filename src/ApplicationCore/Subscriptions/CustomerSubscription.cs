using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as recorded by the billing system.
/// </summary>
public record CustomerSubscription
{
    public required int Id { get; init; }
    public required string State { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>
    /// False once the subscription has reached the end of its life and the shopper may subscribe again.
    /// Problem states (past due, unpaid, on hold, ...) and unknown states still count as live, so that
    /// a second subscription is never created next to one that can recover.
    /// </summary>
    public bool IsLive => State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");

    /// <summary>
    /// When the shopper will next be billed, or null when no further billing is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingAt =>
        !IsLive || CancelAtEndOfPeriod || State is "on_hold" or "suspended"
            ? null
            : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

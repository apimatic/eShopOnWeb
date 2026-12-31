using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription as reported by the billing system. Plan details are null for
/// subscriptions the billing system does not associate with a plan.
/// </summary>
public record BillingSubscription
{
    public required long Id { get; init; }

    /// <summary>The identifier eShopOnWeb assigned to the subscription, if it created it.</summary>
    public string? Reference { get; init; }

    public required string State { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal? Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>
    /// True once the subscription is over, so the shopper may subscribe to the same plan again.
    /// States that can still resume or that carry a debt (on_hold, suspended, unpaid...) are not over.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "trial_ended" or "failed_to_create";

    /// <summary>True while the billing system is still processing the signup.</summary>
    public bool IsPending => State is "pending";

    /// <summary>
    /// When the shopper is billed next, or null when no further billing is due. The billing system
    /// keeps reporting an assessment date for canceled subscriptions, so the date alone is misleading.
    /// The end of the period is when the next charge is regularly due; right after signup it is known first.
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod || State is "on_hold" or "paused" ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

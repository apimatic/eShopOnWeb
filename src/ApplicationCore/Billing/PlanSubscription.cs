using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A user's enrollment in a <see cref="SubscriptionPlan"/>, as reported by the billing system of record.
/// </summary>
public record PlanSubscription
{
    public required long Id { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>The recurring price this subscription pays, which may differ from the plan's current list price.</summary>
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public required string State { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>
    /// True when the subscription is over and the user may enroll in the plan again. Problem states such as
    /// past_due, and temporary ones such as on_hold, still occupy the plan.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>True while the billing system is still processing the signup, which may yet fail.</summary>
    public bool IsPending => State is "pending";

    /// <summary>When the user will next be billed, or null if no further billing is due.</summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

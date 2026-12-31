using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer's enrollment in a plan, as reported by the billing provider.
/// </summary>
public record BillingSubscription(long Id, string State)
{
    /// <summary>Identifier assigned by this application; unique at the billing provider.</summary>
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>
    /// The subscription is over for good, so the shopper may enroll in the same plan again. Every other
    /// state (including past_due, unpaid, on_hold and suspended) can still return to active.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>Signup is still being processed by the billing provider.</summary>
    public bool IsPending => State is "pending";

    /// <summary>When the shopper will next be billed, or null when no further billing is due.</summary>
    public DateTimeOffset? NextBillingAt => HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt;
}

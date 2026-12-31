using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer's enrollment in a plan, as reported by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? PlanHandle,
    string? PlanName,
    decimal Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod)
{
    /// <summary>
    /// True once the subscription is over for good, so that the customer may sign up for the plan again.
    /// Subscriptions that are merely on hold, suspended, unpaid or past due still exist and can resume
    /// billing, so they do not count as ended.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>
    /// True while the billing system is still processing the signup, which can yet fail.
    /// </summary>
    public bool IsBeingCreated => State is "pending";

    /// <summary>
    /// When the customer is next billed, or null if no billing is scheduled. The billing system keeps
    /// reporting an assessment date for subscriptions that will not be billed, hence the filtering.
    /// </summary>
    public DateTimeOffset? NextBillingDate => HasEnded || State is "on_hold" ? null : NextAssessmentAt;
}

using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription as reported by the billing system of record.
/// Plan details are null for subscriptions that are not tied to a plan.
/// </summary>
public record Subscription(
    long Id,
    string? Reference,
    string State,
    long? PlanId,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    bool CancelAtEndOfPeriod)
{
    /// <summary>
    /// True once the subscription is over for good, meaning the shopper may sign up to the plan again.
    /// Paused, suspended and unpaid subscriptions still exist and can resume, so they do not count.
    /// </summary>
    public bool HasEnded => State is "canceled" or "expired" or "failed_to_create" or "trial_ended";

    /// <summary>
    /// When the shopper will next be billed, or null if no further billing is expected.
    /// The billing system keeps reporting an assessment date after cancellation, so it cannot be used as is.
    /// </summary>
    public DateTimeOffset? NextBillingAt =>
        HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;

    /// <summary>
    /// True while the billing system is still processing the sign-up. Dates are not known until it is done.
    /// </summary>
    public bool IsBeingCreated => State is "pending";

    public bool IsForPlan(SubscriptionPlan plan) =>
        PlanId == plan.Id || string.Equals(PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);
}

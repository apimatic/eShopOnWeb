using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer's enrolment in a plan, as reported by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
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
    /// <summary>The billing system is still processing the signup.</summary>
    public bool IsPending => State == SubscriptionStates.Pending;

    /// <summary>The subscription is over, so the shopper may sign up for the same plan again.</summary>
    public bool HasEnded => State is SubscriptionStates.Canceled
        or SubscriptionStates.Expired
        or SubscriptionStates.FailedToCreate
        or SubscriptionStates.TrialEnded;

    /// <summary>When the shopper will next be billed, or null when no further bill is due.</summary>
    public DateTimeOffset? NextBillingDate => HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt;
}

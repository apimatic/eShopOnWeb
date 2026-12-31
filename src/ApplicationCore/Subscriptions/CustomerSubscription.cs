using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as held by the billing system of record.
/// </summary>
public record CustomerSubscription(
    int Id,
    int CustomerId,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt)
{
    // Any state not listed here (including ones added later) counts as ongoing, so that
    // an unfamiliar state never leads to a second enrollment in the same plan.
    public bool IsOngoing => State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");

    public DateTimeOffset? NextBillingDate => IsOngoing ? NextAssessmentAt ?? CurrentPeriodEndsAt : null;
}

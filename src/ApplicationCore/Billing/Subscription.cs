using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription, as reported by the billing system of record.
/// </summary>
public record Subscription
{
    public required long Id { get; init; }

    /// <summary>The value this application assigned to the subscription; unique in the billing system.</summary>
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public required string State { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>
    /// True once the subscription is over and the shopper may subscribe to the plan afresh. Every other
    /// state, including ones added later, counts as still held so that we never risk billing twice.
    /// </summary>
    public bool HasEnded => State is SubscriptionStates.Canceled
        or SubscriptionStates.Expired
        or SubscriptionStates.FailedToCreate
        or SubscriptionStates.TrialEnded;

    /// <summary>
    /// When the shopper will next be billed, or null if no further billing is due. The billing system
    /// keeps reporting an assessment date for subscriptions that will not renew, so it is filtered here.
    /// </summary>
    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod || State == SubscriptionStates.OnHold ? null : NextAssessmentAt;
}

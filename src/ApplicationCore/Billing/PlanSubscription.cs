using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's enrolment in a plan, as reported by the billing system.
/// </summary>
public record PlanSubscription
{
    public required long Id { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public required string State { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>
    /// The billing system's next assessment time. It is reported even for subscriptions that will never be billed
    /// again; use <see cref="NextBillingDate"/> for anything shown to a shopper.
    /// </summary>
    public DateTimeOffset? NextAssessmentAt { get; init; }

    public DateTimeOffset? NextBillingDate =>
        HasEnded || CancelAtEndOfPeriod || State is SubscriptionStates.OnHold or SubscriptionStates.Suspended
            ? null
            : NextAssessmentAt;

    /// <summary>
    /// True once the subscription is over for good, so the shopper may subscribe to the same plan again. Paused or
    /// unpaid subscriptions have not ended: they can resume, and a second one would then be billed alongside.
    /// </summary>
    public bool HasEnded => State is SubscriptionStates.Canceled or SubscriptionStates.Expired
        or SubscriptionStates.TrialEnded or SubscriptionStates.FailedToCreate;
}

public static class SubscriptionStates
{
    public const string Pending = "pending";
    public const string OnHold = "on_hold";
    public const string Suspended = "suspended";
    public const string Canceled = "canceled";
    public const string Expired = "expired";
    public const string TrialEnded = "trial_ended";
    public const string FailedToCreate = "failed_to_create";
}

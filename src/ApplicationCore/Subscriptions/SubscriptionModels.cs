using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The shop user as the billing system knows them.
/// </summary>
/// <param name="Reference">Stable, unique identifier of the user in this application.</param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName);

/// <summary>
/// A plan offered for subscription. The handle is the stable identifier; numeric ids are not.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    long? SetupFeeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit);

public record BillingCustomer(long Id, string Reference);

public record NewSubscription(long CustomerId, string PlanHandle, string Reference);

public record CustomerSubscription
{
    public long Id { get; init; }
    public long CustomerId { get; init; }
    public string? Reference { get; init; }
    public string State { get; init; } = string.Empty;
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public DateTimeOffset? NextBillingAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    public bool IsEnded => SubscriptionStates.IsEnded(State);
}

/// <param name="Created">False when the user already held a live subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

public static class SubscriptionStates
{
    /// <summary>
    /// End-of-life states, after which the user may subscribe to the same plan again. Every other
    /// state (including problem states such as past_due, and any state added in the future) counts
    /// as an existing subscription, so that a second one is never opened alongside it.
    /// </summary>
    public static bool IsEnded(string state) =>
        state is "canceled" or "expired" or "failed_to_create" or "trial_ended";
}

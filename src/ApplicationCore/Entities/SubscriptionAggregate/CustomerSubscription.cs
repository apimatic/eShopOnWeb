using System;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public record CustomerSubscription(
    int? Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt)
{
    private static readonly string[] EndedStates = { "canceled", "expired", "failed_to_create", "trial_ended" };

    /// <summary>
    /// False once the subscription has ended. An unknown state counts as live, so that a second
    /// subscription is never created on a guess.
    /// </summary>
    public bool IsLive => State is null || !EndedStates.Contains(State);

    public bool IsForPlan(string planHandle) =>
        string.Equals(PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);
}

public record BillingCustomer(int Id, string Reference);

/// <param name="Created">False when the shopper already held a live subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

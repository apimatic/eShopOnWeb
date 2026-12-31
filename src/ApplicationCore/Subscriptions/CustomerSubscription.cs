using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A customer's enrollment in a plan, as reported by the billing system.
/// </summary>
/// <param name="Reference">The idempotency reference this app assigned, or null if it was created elsewhere.</param>
/// <param name="PlanHandle">Null when the subscription is not tied to a catalog plan.</param>
/// <param name="NextBillingDate">Null when no further charge is scheduled.</param>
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
    DateTimeOffset? NextBillingDate,
    bool CancelsAtPeriodEnd,
    DateTimeOffset? CreatedAt)
{
    /// <summary>
    /// True when the subscription is over and the customer may sign up for the plan again. Any other
    /// state, including one this app does not know, counts as current so nobody is billed twice.
    /// </summary>
    public bool HasEnded => SubscriptionStates.IsEnded(State);
}

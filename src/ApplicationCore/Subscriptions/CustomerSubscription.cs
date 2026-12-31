using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as reported by the billing system of record.
/// </summary>
public record CustomerSubscription(
    int Id,
    int CustomerId,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    string? PaymentCollectionMethod,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt)
{
    /// <summary>
    /// True when the subscription is over, so the shopper may subscribe to the plan again.
    /// Problem and paused states (past_due, unpaid, on_hold, ...) are not over.
    /// </summary>
    public bool IsEnded => SubscriptionStates.IsEnded(State);
}

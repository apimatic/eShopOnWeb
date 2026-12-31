using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as recorded by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    /// <summary>
    /// False once the subscription has reached a state it does not come back from on its own.
    /// Any other state (including past_due, on_hold or one this code does not know) still
    /// counts as holding the plan, so the shopper is never enrolled a second time.
    /// </summary>
    public bool IsLive => !SubscriptionStates.IsEnded(State);
}

using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription as reported by the billing system.
/// </summary>
public record CustomerSubscription(
    long Id,
    string State,
    string? Reference,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    /// <summary>
    /// False once the subscription has reached an end state, at which point the shopper may subscribe again.
    /// </summary>
    public bool IsLive => !SubscriptionStates.IsEnded(State);

    /// <summary>
    /// When the shopper will next be billed. Ended subscriptions keep their last assessment date in the
    /// billing system, but nothing will be charged, so there is no next billing date.
    /// </summary>
    public DateTimeOffset? NextBillingAt => IsLive && !CancelAtEndOfPeriod ? NextAssessmentAt : null;
}

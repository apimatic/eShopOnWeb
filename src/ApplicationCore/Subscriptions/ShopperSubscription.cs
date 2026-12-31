using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record ShopperSubscription(
    int Id,
    string? Reference,
    int CustomerId,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    // States in which a subscription is over for good. Everything else (including past_due, on_hold,
    // unpaid and any state introduced later) still belongs to the shopper and blocks a second signup.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool IsEnded => EndedStates.Contains(State);

    public bool IsForPlan(string planHandle) => string.Equals(PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);
}

public record NewSubscription(int CustomerId, string PlanHandle, string Reference);

/// <param name="Created">False when the shopper already had the subscription and nothing new was created.</param>
public record SubscribeResult(ShopperSubscription Subscription, bool Created);

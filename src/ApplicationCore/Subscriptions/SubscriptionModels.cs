using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record SubscriberIdentity(string UserId, string UserName, string Email);

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>IsComplete is false when the page cap stopped the walk, so Plans may be a partial list.</summary>
public record SubscriptionPlanListing(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

public record SubscriptionSummary(
    int SubscriptionId,
    string PlanHandle,
    string PlanName,
    decimal Price,
    long PriceInCents,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt);

public record SubscribeResult(SubscriptionSummary Subscription, bool AlreadySubscribed);

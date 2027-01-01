using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The eShopOnWeb user a subscription belongs to.</summary>
public record Subscriber(string UserId, string Email, string UserName);

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plans the app offers. <see cref="IsTruncated"/> is true when the listing was cut short by the page cap.</summary>
public record SubscriptionPlanListing(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

public record SubscriptionInfo(
    int SubscriptionId,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingDate);

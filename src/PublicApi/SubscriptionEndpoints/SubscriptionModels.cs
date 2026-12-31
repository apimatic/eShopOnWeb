using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record SubscribeRequest(string? PlanHandle);
internal sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
internal sealed record MySubscriptionsResponse(IReadOnlyList<ShopperSubscription> Subscriptions);

internal sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit);

internal sealed record ShopperSubscription(
    long Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate);

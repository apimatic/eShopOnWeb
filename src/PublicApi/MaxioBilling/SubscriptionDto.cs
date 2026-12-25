using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public sealed record SubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate);

public sealed record SubscribeResponse(
    string Status,
    SubscriptionDto? Subscription);

public sealed record PendingSubscriptionDto(
    string PlanHandle,
    string Status);

public sealed record MySubscriptionsResponse(
    IReadOnlyList<SubscriptionDto> Subscriptions,
    IReadOnlyList<PendingSubscriptionDto> PendingSubscriptions);

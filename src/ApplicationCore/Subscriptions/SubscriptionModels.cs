using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public sealed record SubscriptionPlanInfo(
    string PlanHandle,
    string Name,
    long? PriceInCents,
    decimal? Price,
    int? Interval,
    string? IntervalUnit,
    string? PricePointHandle);

public sealed record SubscriptionPlanListResult(
    IReadOnlyList<SubscriptionPlanInfo> Plans,
    bool IsPartial);

public sealed record SubscriptionInfo(
    int? Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    int? ProductPricePointId,
    string? ProductPricePointType);

public sealed record SubscribeResult(
    SubscriptionInfo Subscription,
    bool Created);

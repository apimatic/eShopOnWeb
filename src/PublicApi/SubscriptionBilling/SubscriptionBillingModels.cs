using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed record SubscriptionPlanInfo(
    int? Id,
    string Handle,
    string? Name,
    long? PriceInCents,
    decimal? Price,
    int? Interval,
    string? IntervalUnit);

public sealed record PlanCatalogResult(
    IReadOnlyList<SubscriptionPlanInfo> Plans,
    bool IsTruncated);

public sealed record SubscriptionInfo(
    int? Id,
    int? CustomerId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    string? Reference);

public sealed record SubscriptionEnrollmentResult(
    SubscriptionInfo Subscription,
    bool WasCreated);

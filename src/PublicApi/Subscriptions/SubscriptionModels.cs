using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanInfo(string Handle, string? Name, string? Description, long? PriceInCents, decimal? Price, int? Interval, string? IntervalUnit);

public record PlanCatalog(IReadOnlyList<PlanInfo> Plans, bool Truncated);

public record SubscriptionInfo(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record SubscribeResult(SubscriptionInfo Subscription, bool Created);

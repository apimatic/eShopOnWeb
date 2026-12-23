using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    bool IsDefault);

public sealed record SubscriptionDto(
    int Id,
    string PlanHandle,
    string PlanName,
    long? PriceInCents,
    decimal? Price,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingAt);

public sealed record SubscribeResponse(SubscriptionDto Subscription, bool Created);

public sealed record SubscribeRequest
{
    public string? PlanHandle { get; init; }
}

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);

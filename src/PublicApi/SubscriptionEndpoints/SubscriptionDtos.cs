using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(string Handle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string State, DateTimeOffset? NextBillingAt, string? PaymentCollectionMethod);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);
public sealed record SubscribeRequest(string? PlanHandle);

using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? PlanHandle);

public sealed record SubscriptionPlanDto(string PlanHandle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(int Id, string? PlanHandle, string? PlanName,
    long? PriceInCents, string Currency, int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? PlanHandle, string? FirstName = null, string? LastName = null);

public sealed record SubscriptionPlanDto(string Handle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(long Id, string? PlanHandle, string? PlanName,
    long? PriceInCents, string Currency, int? Interval, string? IntervalUnit, string State,
    DateTimeOffset? NextBillingDate);

public sealed record ListSubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);

public sealed record ListMySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

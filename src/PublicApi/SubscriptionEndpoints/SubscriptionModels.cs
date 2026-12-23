using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SubscribeRequest(string? PlanHandle);
public sealed record PlanDto(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public sealed record SubscriptionDto(int Id, PlanDto Plan, string? Currency, string State, DateTimeOffset? NextBillingDate);
public sealed record PlansResponse(IReadOnlyList<PlanDto> Plans);
public sealed record SubscribeResponse(SubscriptionDto Subscription);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

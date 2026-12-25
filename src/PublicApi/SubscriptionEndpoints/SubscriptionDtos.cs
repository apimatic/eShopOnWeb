using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest([Required, StringLength(200)] string PlanHandle);

public sealed record SubscriptionPlanDto(string Handle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long PriceInCents,
    string Currency, int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingDate);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);
public sealed record PendingSubscriptionResponse(string PlanHandle, string Status);

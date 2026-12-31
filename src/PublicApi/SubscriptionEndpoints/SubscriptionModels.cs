using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; init; } = string.Empty;
}

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record ShopperSubscription(
    int Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency,
    int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<ShopperSubscription> Subscriptions);

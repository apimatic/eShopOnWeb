using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record ShopperSubscription(long Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string State, DateTimeOffset? NextBillingDate);

public sealed record ListSubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record ListMySubscriptionsResponse(IReadOnlyList<ShopperSubscription> Subscriptions);

public sealed class SubscribeRequest
{
    [Required]
    [StringLength(255)]
    public string PlanHandle { get; init; } = string.Empty;
}

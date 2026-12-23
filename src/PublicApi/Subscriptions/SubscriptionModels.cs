using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans);

public sealed class SubscribeRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; init; } = string.Empty;

    [StringLength(100)]
    public string? FirstName { get; init; }

    [StringLength(100)]
    public string? LastName { get; init; }
}

public sealed record ShopperSubscription(
    long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string Currency,
    string State, DateTimeOffset? NextBillingAt);

public sealed record ShopperSubscriptionList(IReadOnlyList<ShopperSubscription> Subscriptions);

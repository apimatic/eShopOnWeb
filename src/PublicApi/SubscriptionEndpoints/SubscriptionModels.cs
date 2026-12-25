using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest([Required, StringLength(255)] string ProductHandle);

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record ShopperSubscription(
    long Id, SubscriptionPlan? Plan, string State, DateTimeOffset? NextBillingAt);

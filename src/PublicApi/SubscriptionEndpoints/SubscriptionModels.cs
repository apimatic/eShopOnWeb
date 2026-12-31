using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest
{
    [Required]
    public string ProductHandle { get; init; } = string.Empty;
}

public sealed record SubscriptionPlan(string ProductHandle, string ProductName, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record ShopSubscription(long Id, string? ProductHandle, string? ProductName, long? PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<ShopSubscription> Subscriptions);

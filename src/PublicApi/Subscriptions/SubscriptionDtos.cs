using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? ProductHandle, string? FirstName = null, string? LastName = null);

public sealed record SubscriptionPlanDto(
    string ProductHandle, string Name, string? Description, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record BillingSubscriptionDto(
    long Id, string? ProductHandle, string ProductName, long PriceInCents, string Currency,
    string State, DateTimeOffset? NextBillingDate);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<BillingSubscriptionDto> Subscriptions);

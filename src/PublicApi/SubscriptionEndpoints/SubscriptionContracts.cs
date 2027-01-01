using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(long Id, string? ProductHandle, string? PlanName, long? PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingDate);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);
public sealed record SubscribeRequest(string? ProductHandle);

using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    decimal Price,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool IsDefault);

public sealed record SubscriptionPlansResponse(string Currency, IReadOnlyList<SubscriptionPlanResponse> Plans);

public sealed record SubscribeRequest(string ProductHandle);

public sealed record SubscriptionView(
    int Id,
    string PlanName,
    string ProductHandle,
    decimal Price,
    string Currency,
    string State,
    DateTimeOffset? NextBillingAt);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionView> Subscriptions);

using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanResponse> Plans,
    bool IsTruncated);

public sealed record SubscribeRequest
{
    public string PlanHandle { get; init; } = string.Empty;
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
}

public sealed record SubscriptionResponse(
    int SubscriptionId,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    string State,
    DateTimeOffset? NextBillingDate);

public sealed record SubscribeResult(
    SubscriptionResponse? Subscription,
    bool IsPending);

public sealed record MySubscriptionsResponse(
    IReadOnlyList<SubscriptionResponse> Subscriptions,
    bool IsPending);

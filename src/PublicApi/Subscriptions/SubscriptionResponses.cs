using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanResponse(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

public sealed record MySubscriptionResponse(
    int Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    string State,
    DateTimeOffset? NextBillingAt);

public sealed class SubscribeRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

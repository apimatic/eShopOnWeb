using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit);

public sealed class CreateSubscriptionRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public sealed record SubscriptionDto(
    int Id,
    string PlanHandle,
    string PlanName,
    string State,
    long PriceInCents,
    string Currency,
    DateTimeOffset? NextBillingAt);

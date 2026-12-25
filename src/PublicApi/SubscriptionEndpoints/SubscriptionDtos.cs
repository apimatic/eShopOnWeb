using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; init; } = null!;
}

public sealed record SubscriptionPlanDto(string PlanHandle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long PriceInCents,
    string? Currency, string State, DateTimeOffset? NextBillingAt);

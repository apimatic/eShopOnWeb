using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(
    string Handle, string Name, string? Description, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record SubscriptionDetails(
    long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string Currency,
    int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingAt);

public sealed class SubscribeRequest
{
    [Required]
    public string PlanHandle { get; init; } = string.Empty;
}

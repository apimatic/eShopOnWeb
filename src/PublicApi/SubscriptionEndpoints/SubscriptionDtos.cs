using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string Handle, string Name, string? Description, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record SubscribeRequest([Required] string PlanHandle);

public sealed record SubscriptionDto(
    int Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency,
    string State, DateTimeOffset? NextBillingAt);

using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed record SubscriptionPlanDto(
    string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(
    long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string Currency,
    int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingDate);

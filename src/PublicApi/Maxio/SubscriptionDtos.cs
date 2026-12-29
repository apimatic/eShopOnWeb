using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string? Name, string? Description, long PriceInCents, decimal Price,
    int? Interval, string? IntervalUnit);

public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, long PriceInCents,
    decimal Price, DateTimeOffset? NextBillingDate, DateTimeOffset? CanceledAt);

using System;
using System.Collections.Generic;
namespace Microsoft.eShopWeb.ApplicationCore.Services;

public sealed record SubscriptionPlanDto
{
    public int? Id { get; init; }
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public int? ProductPricePointId { get; init; }
    public string? ProductPricePointHandle { get; init; }
    public int? DefaultProductPricePointId { get; init; }
}

public sealed record SubscriptionPlansResult
{
    public IReadOnlyList<SubscriptionPlanDto> Plans { get; init; } = Array.Empty<SubscriptionPlanDto>();
    public bool IsTruncated { get; init; }
}

public sealed record SubscriptionDto
{
    public int? SubscriptionId { get; init; }
    public string? SubscriptionReference { get; init; }
    public int CustomerId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }
    public string? State { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public int? ProductPricePointId { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

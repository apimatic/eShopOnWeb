using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

public sealed record SubscriptionSummaryDto
{
    public int? Id { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }
    public string? State { get; init; }
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public int? CustomerId { get; init; }
    public int? ProductPricePointId { get; init; }
    public string? PricePointType { get; init; }
}

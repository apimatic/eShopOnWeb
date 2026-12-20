using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A subscription as shown in a shopper's account.</summary>
public sealed class SubscriptionDto
{
    public long Id { get; set; }

    public string State { get; set; } = string.Empty;

    public string? Reference { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    public long? PriceInCents { get; set; }

    public decimal? Price => PriceInCents.HasValue ? PriceInCents.Value / 100m : null;

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    /// <summary>The provider's next assessment date, falling back to the period end.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public long? CustomerId { get; set; }

    public string? CustomerReference { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }
}

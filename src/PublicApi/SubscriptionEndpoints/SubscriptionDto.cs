using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The subscription details confirmed back to the shopper.
/// </summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }

    public string Reference { get; set; } = string.Empty;

    public string State { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    public string PlanName { get; set; } = string.Empty;

    public int PriceInCents { get; set; }

    public decimal Price { get; set; }

    public string? Currency { get; set; }

    public int Interval { get; set; }

    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>
    /// Maxio's current_period_ends_at: the date through which the current term is paid.
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public string? PaymentCollectionMethod { get; set; }
}

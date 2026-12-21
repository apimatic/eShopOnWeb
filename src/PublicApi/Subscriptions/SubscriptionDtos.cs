using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// A plan available for subscription, projected from the configured Maxio product family.
/// </summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? PricePointHandle { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string Currency { get; set; } = "USD";
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
}

/// <summary>
/// A Maxio subscription as seen by the signed-in eShopOnWeb shopper.
/// </summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string Currency { get; set; } = "USD";
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string PaymentCollectionMethod { get; set; } = string.Empty;
}

/// <summary>
/// Result of an idempotent subscribe operation.
/// </summary>
public sealed record SubscribeOutcome(SubscriptionDto Subscription, bool Created);

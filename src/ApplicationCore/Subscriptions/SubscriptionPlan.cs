namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to, as defined in the billing system.
/// </summary>
public record SubscriptionPlan
{
    /// <summary>Stable identifier of the plan. Numeric billing ids are deliberately not exposed: they change on re-seed.</summary>
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    /// <summary>Number of <see cref="IntervalUnit"/>s between renewals.</summary>
    public int Interval { get; init; }
    /// <summary>"month" or "day".</summary>
    public string? IntervalUnit { get; init; }
    /// <summary>True when the merchant requires a stored payment method before the plan can be started.</summary>
    public bool RequiresPaymentMethod { get; init; }
}

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

/// <summary>
/// A recurring plan offered by the billing catalog.
/// </summary>
public sealed class SubscriptionPlan
{
    public int Id { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public int PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string Currency { get; init; } = string.Empty;
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool RequiresPaymentMethod { get; init; }
}
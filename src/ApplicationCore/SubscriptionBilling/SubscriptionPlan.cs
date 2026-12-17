namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class SubscriptionPlan
{
    public int ProductId { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public bool RequireCreditCard { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public int? PricePointId { get; init; }
    public string? PricePointHandle { get; init; }
    public string? PricePointName { get; init; }
}

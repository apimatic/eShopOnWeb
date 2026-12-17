namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionPlan
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public bool? RequireCreditCard { get; init; }
}

namespace Microsoft.eShopWeb.ApplicationCore.Models;

public sealed class SubscriptionPlan
{
    public int ProductId { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public int? PricePointId { get; init; }
    public string? PricePointHandle { get; init; }
    public string? PricePointName { get; init; }
}

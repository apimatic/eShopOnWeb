namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

public sealed record SubscriptionPlanDto
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public int? DefaultPricePointId { get; init; }
    public string? PricePointHandle { get; init; }
    public bool? RequireCreditCard { get; init; }
    public bool IsArchived { get; init; }
}

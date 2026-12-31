namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public record SubscriptionPlan
{
    public int? Id { get; init; }
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    /// <summary>This app captures no payment details, so such a plan is listed but cannot be subscribed to.</summary>
    public bool RequiresPaymentMethod { get; init; }
}

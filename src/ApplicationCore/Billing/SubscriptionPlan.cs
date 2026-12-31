namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to.
/// </summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int Interval { get; init; }
    public string? IntervalUnit { get; init; }

    /// <summary>
    /// True when the billing system only accepts sign-ups that come with a stored payment method.
    /// </summary>
    public bool RequiresPaymentMethod { get; init; }
}

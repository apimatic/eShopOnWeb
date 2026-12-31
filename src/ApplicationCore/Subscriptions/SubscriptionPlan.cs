namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A plan shoppers can subscribe to. Prices are in the currency's minor unit (cents).</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

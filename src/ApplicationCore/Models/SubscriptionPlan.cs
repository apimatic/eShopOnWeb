namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>A purchasable recurring plan from the configured Maxio product family.</summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan offered by the billing system.
/// </summary>
/// <param name="Handle">Stable identifier of the plan. Numeric billing IDs are not stable and are not exposed.</param>
/// <param name="RequiresPaymentMethod">True when the billing system demands a stored payment method at signup.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

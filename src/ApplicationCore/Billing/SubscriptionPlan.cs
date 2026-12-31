namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A plan a shopper can subscribe to. Billed at <paramref name="Price"/> every
/// <paramref name="Interval"/> <paramref name="IntervalUnit"/>(s).
/// </summary>
/// <param name="Currency">ISO currency code, or null when the billing system could not report it.</param>
/// <param name="RequiresPaymentMethod">True when the plan cannot be sold without a stored payment method.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

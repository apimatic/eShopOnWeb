namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A plan the shop offers, as currently published by the billing provider.
/// </summary>
/// <param name="RequiresPaymentMethod">True when the provider will not start this plan without a payment method on file.</param>
/// <param name="Currency">ISO currency code, or null when the provider could not be asked for it.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

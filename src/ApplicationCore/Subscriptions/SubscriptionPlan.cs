namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan offered by the billing system.
/// </summary>
/// <param name="Currency">ISO 4217 code, or null when the billing system could not tell us.</param>
/// <param name="RequiresPaymentMethod">True when the plan may only be sold with a payment method on file.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    long SetupFeeInCents,
    bool RequiresPaymentMethod);

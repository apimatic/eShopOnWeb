namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to.
/// </summary>
/// <param name="Handle">Stable identifier of the plan. Numeric ids are reassigned by the billing system, handles are not.</param>
/// <param name="PriceInCents">Recurring price charged every <paramref name="Interval"/> <paramref name="IntervalUnit"/>s.</param>
/// <param name="Currency">ISO currency code, or null when the billing system did not disclose it.</param>
/// <param name="RequiresPaymentMethod">True when the merchant demands a payment method at signup.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

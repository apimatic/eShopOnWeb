namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to.
/// </summary>
/// <param name="Currency">ISO currency code, or null when the billing system did not report one.</param>
/// <param name="IntervalUnit">"month" or "day"; combined with <paramref name="Interval"/>.</param>
/// <param name="RequiresPaymentMethod">True when sign-up needs a card, which eShopOnWeb cannot take.</param>
public record SubscriptionPlan(
    long Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod = false);

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can browse. <paramref name="Handle"/> is the stable identifier used to subscribe.
/// </summary>
/// <param name="Currency">ISO currency code, or null when the billing system could not report it.</param>
/// <param name="RequiresPaymentMethod">
/// True when the plan can only be bought with a stored payment method, which this flow does not collect.
/// </param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

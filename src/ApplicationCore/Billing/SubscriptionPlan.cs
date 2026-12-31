namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Handle">Stable identifier of the plan. Billing-system numeric ids are deliberately not exposed: they can change.</param>
/// <param name="Currency">ISO currency code, or null when the billing system could not report it.</param>
/// <param name="IntervalUnit">"month" or "day"; combined with <paramref name="Interval"/> gives the billing period.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

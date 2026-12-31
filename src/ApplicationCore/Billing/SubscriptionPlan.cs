namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to, as published by the billing system.
/// </summary>
/// <param name="Handle">Stable identifier of the plan. Numeric ids are deliberately not exposed: the billing system may reassign them.</param>
/// <param name="Price">Recurring price in whole currency units.</param>
/// <param name="Currency">ISO currency code, or null when the billing system did not report one.</param>
/// <param name="Interval">Number of <paramref name="IntervalUnit"/>s between renewals.</param>
/// <param name="IntervalUnit">"month" or "day".</param>
/// <param name="RequiresPaymentMethod">True when the plan cannot be subscribed to without a payment method on file.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

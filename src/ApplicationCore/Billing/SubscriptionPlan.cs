namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan offered by the billing system (a product of the configured product family).
/// </summary>
/// <param name="Handle">Stable, API-facing identifier of the plan. Subscribe requests name a plan by this value.</param>
/// <param name="PriceInCents">Recurring price in the site's currency, in integer cents.</param>
/// <param name="Interval">Number of <paramref name="IntervalUnit"/>s per billing period.</param>
/// <param name="IntervalUnit">Billing period unit as reported by the billing system (e.g. "month", "day").</param>
/// <param name="RequiresPaymentMethod">True when the billing system needs a payment method on file to subscribe.</param>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to.
/// </summary>
/// <param name="Handle">Stable identifier of the plan; pass it back when subscribing.</param>
/// <param name="Interval">Billing period length, in units of <paramref name="IntervalUnit"/> (e.g. 1 month).</param>
/// <param name="RequiresPaymentMethod">True when the plan cannot be subscribed to without a stored payment method.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

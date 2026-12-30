namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to.
/// </summary>
/// <param name="Handle">Stable plan handle — the identifier callers use to subscribe or switch.</param>
/// <param name="Name">Display name.</param>
/// <param name="Description">Optional description.</param>
/// <param name="PriceInCents">Recurring price in the site's currency, in cents.</param>
/// <param name="Interval">Length of one billing period, in <paramref name="IntervalUnit"/>s.</param>
/// <param name="IntervalUnit">Unit of the billing period (for example <c>month</c> or <c>day</c>).</param>
/// <param name="RequiresPaymentMethod">
/// True when the plan cannot be subscribed to without a payment method on file. Such plans are listed
/// but cannot be subscribed to through this API, which captures no payment details.
/// </param>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

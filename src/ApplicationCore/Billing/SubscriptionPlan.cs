namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to, as published by the billing system of record.
/// </summary>
/// <param name="Id">Billing-provider id. Not stable across catalog re-seeds - use <paramref name="Handle"/> as the key.</param>
/// <param name="Handle">Stable, URL-safe identifier of the plan.</param>
/// <param name="PriceInCents">Recurring price per billing interval, in minor units.</param>
/// <param name="Currency">ISO currency code the price is expressed in.</param>
/// <param name="Interval">Length of one billing period, in <paramref name="IntervalUnit"/>s.</param>
/// <param name="IntervalUnit">Unit of the billing period (for example <c>month</c> or <c>day</c>).</param>
/// <param name="SetupFeeInCents">One-off up-front charge, when the plan has one.</param>
/// <param name="RequiresPaymentMethod">True when the provider refuses signups without a payment method on file.</param>
/// <param name="IsDefault">True for the plan used when a subscribe request does not name one.</param>
public sealed record SubscriptionPlan(
    long Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? SetupFeeInCents,
    bool RequiresPaymentMethod,
    bool IsDefault);

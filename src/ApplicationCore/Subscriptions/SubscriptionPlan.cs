namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. Plans are owned by the billing system of record;
/// eShopOnWeb never stores them, it only reads them.
/// </summary>
/// <param name="Id">Billing system identifier. Not stable across catalog re-seeds - never persist or hard-code it.</param>
/// <param name="Handle">Stable, human readable identifier of the plan. This is what callers subscribe with.</param>
/// <param name="Name">Display name.</param>
/// <param name="Description">Optional marketing description.</param>
/// <param name="PriceInCents">Recurring price per billing period, in the smallest currency unit.</param>
/// <param name="Interval">Length of the billing period, expressed in <paramref name="IntervalUnit"/>.</param>
/// <param name="IntervalUnit">Unit of the billing period (<c>month</c> or <c>day</c>).</param>
/// <param name="TrialPriceInCents">Price of the trial period, when the plan has one.</param>
/// <param name="TrialInterval">Length of the trial period, when the plan has one.</param>
/// <param name="TrialIntervalUnit">Unit of the trial period.</param>
/// <param name="SetupFeeInCents">One-off up-front charge, when the plan has one.</param>
/// <param name="RequiresPaymentMethod">Whether the billing system insists on a payment method at signup.</param>
public sealed record SubscriptionPlan(
    string Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? SetupFeeInCents,
    bool RequiresPaymentMethod);

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. Plans are owned by the billing system of record
/// (they are not stored in the eShopOnWeb catalog database).
/// </summary>
public sealed record SubscriptionPlan
{
    /// <summary>Billing-system identifier. Not stable across catalog re-seeds - prefer <see cref="Handle"/>.</summary>
    public required long Id { get; init; }

    /// <summary>Stable API handle of the plan, when the billing system has one.</summary>
    public string? Handle { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    /// <summary>Recurring price, in the minor unit of <see cref="Currency"/>.</summary>
    public required long PriceInCents { get; init; }

    /// <summary>ISO 4217 currency of the billing site; <c>null</c> when it could not be determined.</summary>
    public string? Currency { get; init; }

    /// <summary>Number of <see cref="IntervalUnit"/>s between renewals.</summary>
    public required int Interval { get; init; }

    /// <summary>Unit of the renewal interval, as reported by the billing system (for example <c>month</c> or <c>day</c>).</summary>
    public required string IntervalUnit { get; init; }

    /// <summary>One-off charge taken at signup, if any.</summary>
    public long? SetupFeeInCents { get; init; }

    public int? TrialInterval { get; init; }

    public string? TrialIntervalUnit { get; init; }

    public long? TrialPriceInCents { get; init; }

    /// <summary>Whether the billing system insists on a payment method at signup for this plan.</summary>
    public bool PaymentMethodRequired { get; init; }
}

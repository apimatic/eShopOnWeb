namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. Plans are owned by the billing provider
/// (the system of record); eShopOnWeb never stores them.
/// </summary>
public sealed record SubscriptionPlan
{
    /// <summary>Provider-assigned id. Not stable across catalog re-seeds - use <see cref="Handle"/> as the key.</summary>
    public long Id { get; init; }

    /// <summary>Stable, human-readable identifier of the plan.</summary>
    public required string Handle { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    /// <summary>Recurring price, in the smallest currency unit.</summary>
    public long PriceInCents { get; init; }

    /// <summary>Length of one billing period, expressed in <see cref="IntervalUnit"/>s.</summary>
    public int Interval { get; init; }

    /// <summary>Unit of <see cref="Interval"/>: <c>month</c> or <c>day</c>.</summary>
    public required string IntervalUnit { get; init; }

    /// <summary>One-off setup fee charged at signup, if any.</summary>
    public long? InitialChargeInCents { get; init; }

    public long? TrialPriceInCents { get; init; }

    public int? TrialInterval { get; init; }

    public string? TrialIntervalUnit { get; init; }
}

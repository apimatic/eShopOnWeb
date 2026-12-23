namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A recurring plan a shopper can subscribe to. Plans are owned by the billing system of record
/// (Maxio Advanced Billing "products"); eShopOnWeb never stores them, it only reads them.
/// </summary>
public sealed record SubscriptionPlan
{
    /// <summary>Billing-system id. Not stable across catalog re-seeds - use <see cref="Handle"/> as the key.</summary>
    public required long Id { get; init; }

    /// <summary>The stable API handle used to subscribe to this plan.</summary>
    public required string Handle { get; init; }

    public required string Name { get; init; }
    public string? Description { get; init; }

    /// <summary>Recurring price in the smallest currency unit (e.g. cents).</summary>
    public required long PriceInCents { get; init; }

    /// <summary>Number of <see cref="IntervalUnit"/>s between renewals (e.g. 1 + "month" = monthly).</summary>
    public required int Interval { get; init; }
    public required string IntervalUnit { get; init; }

    /// <summary>One-off amount charged at signup, if any.</summary>
    public long? InitialChargeInCents { get; init; }

    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public long? TrialPriceInCents { get; init; }

    /// <summary>
    /// True when the billing system demands a payment profile at signup. This API does not capture
    /// payment details, so such plans are listed but cannot be subscribed to here.
    /// </summary>
    public bool RequiresPaymentMethod { get; init; }
}

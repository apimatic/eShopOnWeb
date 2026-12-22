namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan offered by the billing system of record.
/// </summary>
/// <remarks>
/// Plans are owned and priced by the billing system; nothing about them is stored locally.
/// This is the read-only projection the app needs in order to offer plans to a shopper and
/// to confirm what they signed up for.
/// </remarks>
public class SubscriptionPlan
{
    /// <summary>
    /// Stable billing-system handle for the plan.
    /// </summary>
    /// <remarks>
    /// Preferred over the numeric billing-system id, which is not guaranteed to be stable
    /// across catalog re-seeds.
    /// </remarks>
    public string Handle { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string? Description { get; init; }

    /// <summary>The recurring price, expressed in the smallest currency unit (cents).</summary>
    public int PriceInCents { get; init; }

    /// <summary>The recurring price, expressed in whole currency units.</summary>
    public decimal Price => PriceInCents / 100m;

    /// <summary>Number of <see cref="IntervalUnit"/> between billings.</summary>
    public int? Interval { get; init; }

    /// <summary>Unit of <see cref="Interval"/>, e.g. "month" or "day".</summary>
    public string? IntervalUnit { get; init; }

    /// <summary>Whether the billing system requires a payment method before the plan can be enrolled.</summary>
    public bool RequiresCreditCard { get; init; }

    public bool Taxable { get; init; }
}
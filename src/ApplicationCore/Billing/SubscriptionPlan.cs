namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring-subscription plan (a "product" in Maxio Advanced Billing terms)
/// offered for purchase, including its recurring price.
/// </summary>
public class SubscriptionPlan
{
    /// <summary>
    /// Billing-system identifier of the plan (Maxio product id). Not stable across
    /// catalog re-seeds; prefer <see cref="Handle"/> for stable references.
    /// </summary>
    public long Id { get; init; }

    /// <summary>
    /// Stable, human-friendly API handle of the plan.
    /// </summary>
    public string Handle { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string? Description { get; init; }

    /// <summary>
    /// Recurring price in the smallest currency unit (cents).
    /// </summary>
    public long PriceInCents { get; init; }

    /// <summary>
    /// Recurring price expressed in major currency units.
    /// </summary>
    public decimal Price => PriceInCents / 100m;

    /// <summary>
    /// Number of <see cref="IntervalUnit"/>s between billings (e.g. 1 for monthly).
    /// </summary>
    public int Interval { get; init; }

    /// <summary>
    /// Billing period unit, e.g. "day", "week", "month", "year".
    /// </summary>
    public string IntervalUnit { get; init; } = string.Empty;

    public bool Taxable { get; init; }
}
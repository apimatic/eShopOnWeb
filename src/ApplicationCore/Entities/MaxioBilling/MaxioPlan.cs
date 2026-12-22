namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A subscription plan (Maxio "product") available for subscription,
/// projected from the Billing API product representation.
/// </summary>
public class MaxioPlan
{
    public long Id { get; init; }

    public string? Handle { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? Description { get; init; }

    public long PriceInCents { get; init; }

    public int Interval { get; init; }

    /// <summary>"month" or "day".</summary>
    public string IntervalUnit { get; init; } = string.Empty;

    /// <summary>Whether a payment method is required to subscribe to this plan.</summary>
    public bool RequireCreditCard { get; init; }

    public bool Taxable { get; init; }

    public long? InitialChargeInCents { get; init; }

    public long? TrialPriceInCents { get; init; }

    public int? TrialInterval { get; init; }

    public string? TrialIntervalUnit { get; init; }
}
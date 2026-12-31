using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public long? TrialPriceInCents { get; init; }
    public long? SetupFeeInCents { get; init; }
    public bool RequiresPaymentMethod { get; init; }
}

/// <param name="Plans">The plans on offer.</param>
/// <param name="IsTruncated">True when the catalog was too large to read in full, so <paramref name="Plans"/> is partial.</param>
public record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);

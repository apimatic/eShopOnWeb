using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A recurring plan a shopper can subscribe to. Amounts are in the smallest currency unit.</summary>
public record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }
    public long? TrialPriceInCents { get; init; }
    public long? SetupFeeInCents { get; init; }
    public bool RequiresPaymentMethod { get; init; }
}

/// <param name="Plans">The plans on offer.</param>
/// <param name="Currency">ISO currency of the plan prices; null when it could not be determined.</param>
/// <param name="IsPartial">True when the provider holds more plans than were read.</param>
public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, string? Currency, bool IsPartial);

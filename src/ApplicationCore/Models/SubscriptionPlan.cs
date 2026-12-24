namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>
/// A recurring subscription plan exposed by the billing system.
/// </summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? TrialPriceInCents)
{
    public decimal Price => PriceInCents / 100m;

    public bool HasTrial => TrialInterval is > 0;
}
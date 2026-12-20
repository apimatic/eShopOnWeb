namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

/// <summary>
/// A subscription plan offered by eShopOnWeb, projected from a Maxio product.
/// Handles (not numeric ids) are the stable identity of a plan.
/// </summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    int Interval,
    string IntervalUnit,
    decimal? InitialCharge,
    decimal? TrialPrice,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequiresPaymentMethod,
    string? PricePointName,
    string ProductFamilyHandle);

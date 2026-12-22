namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// A subscribable plan (product) exposed by the billing system of record,
/// projected to the shape the storefront needs.
/// </summary>
public record SubscriptionPlanInfo(
    long Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? InitialChargeInCents,
    bool Taxable,
    bool RequireCreditCard,
    string? FamilyHandle,
    string? FamilyName);
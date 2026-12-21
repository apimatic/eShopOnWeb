namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

/// <summary>
/// An available subscription plan: one product of the configured Maxio product family.
/// Application-level projection of the provider's product model — no SDK types cross
/// the layer boundary.
/// </summary>
public sealed record SubscriptionPlanInfo(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    long? TrialPriceInCents,
    bool? RequireCreditCard,
    bool? Taxable);
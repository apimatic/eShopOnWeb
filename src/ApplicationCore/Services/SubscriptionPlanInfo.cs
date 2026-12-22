namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// One subscribable plan offered by the configured product family.
/// <see cref="IntervalUnit"/> carries the provider's wire value ("month"/"day").
/// </summary>
public record SubscriptionPlanInfo(
    string Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    bool? Taxable);
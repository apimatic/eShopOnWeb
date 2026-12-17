namespace Microsoft.eShopWeb.ApplicationCore.Subscription;

public sealed record SubscriptionPlanInfo(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    decimal? Price,
    int? Interval,
    string? IntervalUnit,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    int? ExpirationInterval,
    string? ExpirationIntervalUnit,
    bool? RequireCreditCard,
    bool? Taxable);

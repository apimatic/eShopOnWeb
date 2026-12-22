namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>One subscribable price point of a plan (provider-agnostic view of a Maxio product price point).</summary>
public sealed record SubscriptionPlanPricePointInfo(
    int? Id,
    string? Handle,
    string? Name,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? Type);
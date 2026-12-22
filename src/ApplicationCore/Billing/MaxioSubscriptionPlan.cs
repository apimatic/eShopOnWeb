namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscription plan (Maxio "product") offered by the configured product family.
/// </summary>
public sealed record MaxioSubscriptionPlan(
    long Id,
    string Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    bool Taxable);
namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A subscribable plan offered by the billing system of record (Maxio product within the
/// configured product family). Mirrors the subset of the Maxio Product schema that the
/// storefront needs; the Maxio product <c>handle</c> is the stable identifier used to subscribe.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);
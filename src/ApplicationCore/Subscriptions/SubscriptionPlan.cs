
namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription plan offered by the billing system of record (Maxio Advanced Billing).
/// In Maxio terms a plan is a <c>product</c> belonging to a product family; the
/// <see cref="Handle"/> is the stable identifier used for subscribing (numeric IDs
/// are reassigned by Maxio when a site is re-seeded).
/// </summary>
public record SubscriptionPlan(
    long Id,
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool Taxable);
namespace Microsoft.eShopWeb.ApplicationCore.Models.Billing;

/// <summary>
/// A purchasable recurring plan, projected from the Maxio catalog configured for this site.
/// Numeric Maxio ids are intentionally exposed only as an implementation detail of the
/// subscription request; handles are the stable identity of a plan.
/// </summary>
public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    int ProductId,
    int PricePointId,
    string? PricePointHandle,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);

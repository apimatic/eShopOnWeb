namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A subscription plan (Maxio product) offered by the configured product family.
/// </summary>
/// <param name="Id">Maxio product id.</param>
/// <param name="Handle">Stable Maxio product handle (e.g. "eshop-pro").</param>
/// <param name="Name">Plan display name.</param>
/// <param name="Description">Plan description, when the catalog supplies one.</param>
/// <param name="PriceInCents">Recurring price in cents.</param>
/// <param name="Interval">Billing interval count.</param>
/// <param name="IntervalUnit">Billing interval unit wire value ("day" or "month").</param>
public sealed record SubscriptionPlan(
    int? Id,
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);
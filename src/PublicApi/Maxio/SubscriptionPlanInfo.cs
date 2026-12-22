namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// An SDK-agnostic view of one subscription plan (a Maxio product in the configured
/// product family), as returned by <see cref="ISubscriptionPlanService"/>.
/// </summary>
/// <param name="Id">Maxio product id.</param>
/// <param name="Handle">Maxio product handle — the value <c>POST /api/subscriptions</c> accepts.</param>
/// <param name="Name">Display name.</param>
/// <param name="PriceInCents">Plan price in cents.</param>
/// <param name="Interval">Billing interval magnitude (e.g. 1).</param>
/// <param name="IntervalUnit">Billing interval unit wire value (e.g. "month").</param>
public record SubscriptionPlanInfo(
    int? Id,
    string? Handle,
    string? Name,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);
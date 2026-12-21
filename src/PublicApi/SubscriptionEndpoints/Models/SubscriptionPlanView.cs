namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Models;

public sealed record SubscriptionPlanView(
    int ProductId,
    string Handle,
    string Name,
    long PriceInCents,
    decimal Price,
    int? Interval,
    string? IntervalUnit);

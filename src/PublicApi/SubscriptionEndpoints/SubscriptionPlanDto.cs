namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit);

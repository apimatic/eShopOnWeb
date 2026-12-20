namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed record PlanCandidate(
    string Handle,
    long ProductId,
    string Name,
    string Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit);

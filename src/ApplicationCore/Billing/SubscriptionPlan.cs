namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit,
    long? ProductPricePointId,
    bool RequireCreditCard);

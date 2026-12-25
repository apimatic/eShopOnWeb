namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long? PriceInCents,
    decimal? Price,
    int? BillingInterval,
    string? BillingIntervalUnit,
    bool RequiresPaymentMethod,
    string? PricePointHandle);

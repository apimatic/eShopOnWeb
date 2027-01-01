namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int BillingInterval,
    string BillingIntervalUnit,
    bool RequiresCreditCard,
    bool IsDefault);

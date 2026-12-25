namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public sealed record SubscriptionCommandResult(
    bool Created,
    bool Pending,
    SubscriptionDto? Subscription);

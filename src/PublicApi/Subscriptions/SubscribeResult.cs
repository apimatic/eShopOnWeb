namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeResult(
    bool Created,
    bool IsProvisioning,
    SubscriptionSummaryDto? Subscription);

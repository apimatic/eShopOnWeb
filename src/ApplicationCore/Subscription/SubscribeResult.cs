namespace Microsoft.eShopWeb.ApplicationCore.Subscription;

public sealed record SubscribeResult(
    SubscriptionInfo Subscription,
    bool Created);

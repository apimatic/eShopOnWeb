namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionChangeResult(
    SubscriptionDetails Subscription,
    bool Created);

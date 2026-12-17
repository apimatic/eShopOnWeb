namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record SubscribeResult(BillingSubscription Subscription, bool Created);

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscribeResult(BillingSubscription Subscription, bool Created);

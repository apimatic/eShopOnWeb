namespace Microsoft.eShopWeb.ApplicationCore.Models.Billing;

public sealed record SubscriberIdentity(string UserId, string UserName, string Email);

public sealed record SubscribeOutcome(BillingSubscription Subscription, bool AlreadyExisted);

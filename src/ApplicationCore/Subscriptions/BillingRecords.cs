namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record BillingCustomer(long Id, string Reference);

public record NewSubscription(long CustomerId, string PlanHandle, string Reference);

/// <param name="Subscription">The subscription the user now holds.</param>
/// <param name="Created">False when the user was already subscribed and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

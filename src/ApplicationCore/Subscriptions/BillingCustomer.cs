namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record NewSubscription(long CustomerId, string PlanHandle, string Reference);

/// <summary>
/// The signed-in eShop user, as far as billing is concerned.
/// </summary>
public record Shopper(string UserName, string Email);

/// <param name="Created">False when the shopper already held the plan and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

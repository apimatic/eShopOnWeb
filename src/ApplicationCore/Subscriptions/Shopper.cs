namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The authenticated eShopOnWeb user, as far as billing needs to know them.
/// </summary>
public record Shopper(string UserName, string Email);

/// <summary>
/// The details used to create the shopper's customer record in the billing system.
/// </summary>
public record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);

/// <param name="Created">False when the shopper already held a live subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

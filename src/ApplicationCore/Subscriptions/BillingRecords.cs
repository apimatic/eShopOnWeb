namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A customer record held by the billing system.</summary>
public record BillingCustomer(long Id, string Reference);

/// <summary>Details needed to create a customer in the billing system.</summary>
public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

/// <summary>Details needed to enroll a customer in a plan.</summary>
/// <param name="Reference">Unique within the billing system; a second subscription with the same value is rejected.</param>
public record NewSubscription(long CustomerId, string PlanHandle, string Reference);

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper already held a live subscription to the plan.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

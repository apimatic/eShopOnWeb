namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record NewBillingSubscription(long CustomerId, string PlanHandle, string Reference);

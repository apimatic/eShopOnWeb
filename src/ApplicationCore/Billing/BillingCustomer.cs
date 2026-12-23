namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A customer record that exists in the billing system.</summary>
public record BillingCustomer(long Id);

/// <summary>A customer to create. <paramref name="Reference"/> must be unique in the billing system.</summary>
public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

/// <summary>A subscription to create. <paramref name="Reference"/> must be unique in the billing system.</summary>
public record NewSubscription(string Reference, long CustomerId, string PlanHandle);

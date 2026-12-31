namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public sealed record BillingCustomer(long Id, string? Reference);

public sealed record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);

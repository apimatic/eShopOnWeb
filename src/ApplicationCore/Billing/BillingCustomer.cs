namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public record BillingCustomer(int Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>What the billing provider is told about a shopper.</summary>
public record BillingCustomerDetails(string Reference, string FirstName, string LastName, string Email);

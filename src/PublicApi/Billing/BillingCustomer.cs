namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The eShopOnWeb user as the billing provider should know them.</summary>
/// <param name="Reference">Stable, unique identifier linking the billing customer to the user.</param>
public record BillingCustomer(string Reference, string Email, string FirstName, string LastName);

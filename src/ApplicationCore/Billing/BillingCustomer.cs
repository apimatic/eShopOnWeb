namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Id">Identifier assigned by the billing provider.</param>
/// <param name="Reference">Identifier assigned by this application; unique at the billing provider.</param>
public record BillingCustomer(long Id, string Reference);

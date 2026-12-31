namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer record in the billing system.
/// </summary>
public record BillingCustomer(long Id, string Reference);

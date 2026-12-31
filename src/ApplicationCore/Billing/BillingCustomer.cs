namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer record held by the billing system.
/// </summary>
/// <param name="Id">The billing system's id.</param>
/// <param name="Reference">This application's unique key for the customer.</param>
public record BillingCustomer(long Id, string? Reference);

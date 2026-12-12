namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A customer record in the billing system.</summary>
/// <param name="Id">The billing system's customer id.</param>
/// <param name="Reference">The application-supplied reference that identifies the shopper in the billing system.</param>
public sealed record BillingCustomer(int Id, string? Reference);

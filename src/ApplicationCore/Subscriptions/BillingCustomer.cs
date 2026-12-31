namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The billing system's customer record for a shopper.
/// </summary>
public record BillingCustomer(long Id, string Reference);

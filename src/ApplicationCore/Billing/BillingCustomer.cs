namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A customer as held by the billing provider.</summary>
public sealed record BillingCustomer(int Id, string? Reference);

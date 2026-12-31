namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The billing system's record of an eShopOnWeb user.
/// </summary>
public record BillingCustomer(long Id, string? Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The billing system's record of an eShopOnWeb user.
/// </summary>
/// <param name="Id">Identifier assigned by the billing system.</param>
/// <param name="Reference">Identifier assigned by eShopOnWeb; unique within the billing system.</param>
public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

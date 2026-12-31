namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Id">The provider's id for the customer.</param>
/// <param name="Reference">Our own unique reference for the customer.</param>
public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

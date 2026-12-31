namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The shopper on whose behalf billing is performed.</summary>
public record Subscriber(string UserName, string Email);

public record BillingCustomer(int Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user on whose behalf a billing operation is performed.
/// </summary>
/// <param name="UserName">The user name, which is also what identifies a buyer on baskets and orders.</param>
/// <param name="Email">Where the billing system sends invoices and notices.</param>
public record Subscriber(string UserName, string Email);

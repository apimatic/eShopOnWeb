namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user on whose behalf a billing operation runs.
/// </summary>
/// <param name="UserName">Unique, immutable user name. It identifies the user to the billing system.</param>
/// <param name="Email">Address the billing system sends invoices to.</param>
public record Subscriber(string UserName, string Email);

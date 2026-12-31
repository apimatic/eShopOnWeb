namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user a billing operation is performed for.
/// </summary>
/// <param name="UserName">
/// The user's canonical user name. This is the same key baskets and orders use as their buyer id.
/// </param>
/// <param name="Email">Where the billing system sends invoices.</param>
public record Shopper(string UserName, string Email);

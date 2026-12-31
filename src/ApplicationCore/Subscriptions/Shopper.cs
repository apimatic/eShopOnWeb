namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The signed-in eShopOnWeb user, as far as billing is concerned.
/// </summary>
/// <param name="UserName">The Identity user name. eShopOnWeb also uses it as the BuyerId of baskets and orders.</param>
/// <param name="Email">Where the billing system should reach the shopper.</param>
public record Shopper(string UserName, string Email);

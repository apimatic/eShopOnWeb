namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The authenticated eShopOnWeb user on whose behalf billing operations are performed.
/// </summary>
/// <param name="UserName">The immutable, unique user name (the same value used as BuyerId for baskets and orders).</param>
/// <param name="Email">Where billing correspondence is sent.</param>
public record Shopper(string UserName, string Email);

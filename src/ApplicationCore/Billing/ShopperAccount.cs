namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The store account a subscription is billed to.
/// </summary>
public record ShopperAccount(string UserName, string Email);

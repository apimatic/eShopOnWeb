namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The signed-in eShopOnWeb user on whose behalf billing calls are made.
/// </summary>
public record Shopper(string UserName, string Email);

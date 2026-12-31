namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user being billed. <paramref name="UserName"/> is the identity key (as it is for baskets and orders).
/// </summary>
public record Subscriber(string UserName, string Email);

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The shopper a billing operation is performed for.
/// </summary>
/// <param name="UserName">The eShopOnWeb user name, i.e. the same value used as BuyerId for baskets and orders.</param>
/// <param name="Email">Where billing correspondence for the shopper goes.</param>
public record Subscriber(string UserName, string Email);

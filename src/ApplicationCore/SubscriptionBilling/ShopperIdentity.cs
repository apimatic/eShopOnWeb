namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// The authenticated eShopOnWeb shopper for whom a Maxio customer/subscription is managed.
/// </summary>
public sealed record ShopperIdentity(
    string UserId,
    string UserName,
    string Email,
    string FirstName,
    string LastName);
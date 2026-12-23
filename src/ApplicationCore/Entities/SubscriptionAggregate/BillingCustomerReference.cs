using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Derives the billing-system customer "reference" for an eShopOnWeb shopper. This value is the durable
/// link between the two systems: no local mapping table exists, so it must be stable and deterministic.
/// </summary>
/// <remarks>
/// It is built from the shopper's buyer id - the user name carried by the access token, the same key
/// Basket and Order use as <c>BuyerId</c>. The user name is immutable in eShopOnWeb, and unlike the Identity
/// user id it survives a restart on the in-memory database (which re-seeds users with new ids), so a
/// shopper always resolves to the same billing customer.
/// </remarks>
public static class BillingCustomerReference
{
    public const string Prefix = "eshop-buyer-";

    public static string For(string buyerId)
    {
        Guard.Against.NullOrWhiteSpace(buyerId, nameof(buyerId));
        return Prefix + buyerId.Trim().ToLowerInvariant();
    }
}

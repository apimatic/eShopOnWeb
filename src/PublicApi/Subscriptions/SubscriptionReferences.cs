using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Stable Maxio references derived from the authenticated eShopOnWeb identity. They are the
/// source of truth for the user-to-customer / user-to-subscription mapping, so the mapping
/// survives application restarts (including the in-memory database used in this sample).
/// </summary>
public static class SubscriptionReferences
{
    public static string ForCustomer(string identity) => "eshop-customer-" + Hash(identity);

    public static string ForSubscription(string identity) => "eshop-subscription-" + Hash(identity);

    public static (string FirstName, string LastName) DeriveName(string identity)
    {
        var localPart = identity.Split('@', 2)[0];
        var domain = identity.Contains('@') ? identity.Split('@', 2)[1] : string.Empty;
        var domainName = domain.Split('.', 2)[0];

        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
        var lastName = string.IsNullOrWhiteSpace(domainName) ? "Customer" : domainName;
        return (firstName, lastName);
    }

    private static string Hash(string identity)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(identity.Trim().ToLowerInvariant()));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }
}

using System;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record CustomerProfile(string UserIdentity, string Email, string FirstName, string LastName)
{
    public static CustomerProfile FromIdentity(string username)
    {
        var identity = username.Trim();
        var atIndex = identity.IndexOf('@');
        var email = atIndex > 0 ? identity : $"{identity}@eshop.local";
        var localPart = atIndex > 0 ? identity[..atIndex] : identity;
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? ToTitleCase(parts[0]) : "eShop";
        var lastName = parts.Length > 1 ? ToTitleCase(string.Join(" ", parts.Skip(1))) : "Customer";

        return new CustomerProfile(identity, email, firstName, lastName);
    }

    private static string ToTitleCase(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return char.ToUpperInvariant(value[0]) + value[1..];
    }
}

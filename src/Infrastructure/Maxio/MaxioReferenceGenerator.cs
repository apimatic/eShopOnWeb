using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal static class MaxioReferenceGenerator
{
    public static string BuildUserReference(string userName)
    {
        var normalized = (userName ?? string.Empty).Trim().ToLowerInvariant();
        return "eshop-user-" + Hash(normalized);
    }

    public static string BuildSubscriptionReference(string userReference, string planHandle)
    {
        var normalizedPlan = (planHandle ?? string.Empty).Trim().ToLowerInvariant();
        return "eshop-sub-" + Hash(userReference + ":" + normalizedPlan);
    }

    public static (string Email, string FirstName, string LastName) BuildCustomerIdentity(string userName)
    {
        var trimmed = (userName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            trimmed = "unknown";
        }

        var email = trimmed.Contains('@') ? trimmed : trimmed + "@eshop.local";
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[1] : "Shopper";

        return (email, Truncate(firstName, 50), Truncate(lastName, 50));
    }

    private static string Hash(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value.Substring(0, maxLength);
    }
}

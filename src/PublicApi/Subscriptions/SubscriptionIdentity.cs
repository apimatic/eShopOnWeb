using System;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionIdentity
{
    public static string GetReference(ClaimsPrincipal user)
    {
        var value = user.FindFirst(ClaimTypes.Name)?.Value
                    ?? user.FindFirst("unique_name")?.Value
                    ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                    ?? user.Identity?.Name;

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("The authenticated user does not have a usable name claim.");
        }

        return value.Trim().ToLowerInvariant();
    }

    public static string GetEmail(ClaimsPrincipal user, string reference)
    {
        var email = user.FindFirst(ClaimTypes.Email)?.Value
                    ?? user.FindFirst("email")?.Value;
        return string.IsNullOrWhiteSpace(email) ? reference : email.Trim();
    }

    public static (string FirstName, string LastName) GetName(ClaimsPrincipal user, string reference)
    {
        var givenName = user.FindFirst(ClaimTypes.GivenName)?.Value
                        ?? user.FindFirst("given_name")?.Value;
        var familyName = user.FindFirst(ClaimTypes.Surname)?.Value
                         ?? user.FindFirst("family_name")?.Value;

        if (!string.IsNullOrWhiteSpace(givenName) || !string.IsNullOrWhiteSpace(familyName))
        {
            return (
                string.IsNullOrWhiteSpace(givenName) ? "eShop" : givenName.Trim(),
                string.IsNullOrWhiteSpace(familyName) ? "Customer" : familyName.Trim());
        }

        var localPart = reference.Split('@', 2)[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return (parts[0], parts[^1]);
        }

        return (string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart, "Customer");
    }
}

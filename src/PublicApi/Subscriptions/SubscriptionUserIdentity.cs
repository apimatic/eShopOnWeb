using System;
using System.Linq;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionUserIdentity
{
    public static bool TryFromPrincipal(ClaimsPrincipal? principal, out SubscriptionUser user)
    {
        user = null!;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var reference = FirstClaim(principal,
            ClaimTypes.Name,
            "unique_name",
            ClaimTypes.NameIdentifier,
            "sub",
            "nameid");
        if (string.IsNullOrWhiteSpace(reference))
        {
            return false;
        }

        reference = reference.Trim();
        var email = FirstClaim(principal,
            ClaimTypes.Email,
            "email",
            ClaimTypes.Name,
            "unique_name") ?? reference;
        email = email.Trim();
        if (!email.Contains('@'))
        {
            email = $"{email}@eshoponweb.local";
        }

        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShopOnWeb" : localPart;
        if (firstName.Length > 50)
        {
            firstName = firstName[..50];
        }

        user = new SubscriptionUser(reference, email, firstName, "Customer");
        return true;
    }

    private static string? FirstClaim(ClaimsPrincipal principal, params string[] claimTypes)
    {
        foreach (var claimType in claimTypes)
        {
            var value = principal.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}

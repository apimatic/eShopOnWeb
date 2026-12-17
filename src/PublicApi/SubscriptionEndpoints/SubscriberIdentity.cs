using System.Linq;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberIdentity
{
    public static SubscriberInfo? FromClaimsPrincipal(ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            userName = principal.FindFirstValue(ClaimTypes.Name);
        }

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        userName = userName.Trim();
        var email = userName.Contains('@') ? userName : $"{userName}@eshop.local";
        var localPart = email.Split('@', 2)[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, System.StringSplitOptions.RemoveEmptyEntries);

        string firstName;
        string lastName;
        if (parts.Length > 1)
        {
            firstName = parts[0];
            lastName = string.Join(" ", parts.Skip(1));
        }
        else
        {
            firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
            lastName = "Shopper";
        }

        return new SubscriberInfo(userName, email, firstName, lastName);
    }
}

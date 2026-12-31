using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>
    /// Maps the token's identity to a subscriber, or null when no such user exists. The stored user
    /// name is used rather than the claim, which carries whatever casing was typed at sign-in.
    /// The user name is stable across database re-seeds, unlike the identity row's id.
    /// </summary>
    public static async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var claimedName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(claimedName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(claimedName);
        if (user?.UserName is not { } userName)
        {
            return null;
        }

        var email = user.Email ?? userName;

        // Maxio requires a first and last name; eShopOnWeb does not collect either.
        return new Subscriber(userName.ToLowerInvariant(), email, email.Split('@')[0], "eShopOnWeb");
    }
}

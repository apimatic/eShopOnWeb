using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>
    /// Maps the token's identity to the user being billed; null when the account no longer exists.
    /// </summary>
    public static async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(userName)) return null;

        var user = await userManager.FindByNameAsync(userName);
        if (user?.UserName is null) return null;

        // The user name, not the identity key, is the reference: it survives a database re-seed.
        // It is lower-cased because Identity treats user names as case-insensitive and Maxio may not.
        return new Subscriber(user.UserName.ToLowerInvariant(), user.Email ?? user.UserName);
    }
}

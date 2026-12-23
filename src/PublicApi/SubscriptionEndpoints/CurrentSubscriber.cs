using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class CurrentSubscriber
{
    /// <summary>
    /// The shopper named by the access token, or null if that account no longer exists. Nothing in a
    /// request body can select whose subscriptions are acted on.
    /// </summary>
    public static async Task<Subscriber?> FindAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(userName)) return null;

        var user = await userManager.FindByNameAsync(userName);
        if (user?.UserName is null) return null;

        // The stored user name, not the token's copy, whose casing is whatever was typed at sign-in.
        return new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}

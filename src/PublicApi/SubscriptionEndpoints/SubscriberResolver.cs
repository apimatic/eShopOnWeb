using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>
    /// Identifies the caller from the token alone, then reads the stored account so that the
    /// user name and email are the canonical ones. Null when the account no longer exists.
    /// </summary>
    public static async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);

        return user?.UserName is null ? null : new Subscriber(user.UserName, user.Email);
    }
}

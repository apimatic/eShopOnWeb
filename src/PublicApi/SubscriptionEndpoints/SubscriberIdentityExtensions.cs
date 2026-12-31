using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriberIdentityExtensions
{
    /// <summary>
    /// Resolves the eShopOnWeb user named by the bearer token, or null if there is no such user.
    /// The caller's identity only ever comes from the token, never from the request.
    /// </summary>
    public static async Task<SubscriberIdentity?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        return user?.UserName is null ? null : new SubscriberIdentity(user.UserName, user.Email ?? user.UserName);
    }
}

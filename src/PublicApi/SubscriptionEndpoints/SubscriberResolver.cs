using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>
    /// Maps the token's name claim to an account. Null when the account no longer exists,
    /// so a stale token cannot create billing records.
    /// </summary>
    public static async Task<SubscriberIdentity?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(userName)) return null;

        var user = await userManager.FindByNameAsync(userName);
        if (user?.UserName is null) return null;

        return new SubscriberIdentity(user.UserName, user.Email ?? user.UserName);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class ShopperExtensions
{
    /// <summary>
    /// The account named by the access token, or null if it no longer exists. Identity comes only
    /// from the token, never from the request, so callers can only act for themselves.
    /// </summary>
    public static async Task<Shopper?> FindShopperAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        return user?.UserName is null ? null : new Shopper(user.UserName, user.Email ?? user.UserName);
    }
}

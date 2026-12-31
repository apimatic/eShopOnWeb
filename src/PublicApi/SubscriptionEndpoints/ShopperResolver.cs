using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class ShopperResolver
{
    /// <summary>
    /// The shopper named by the bearer token. The identity never comes from the request itself.
    /// </summary>
    /// <returns>Null when the token does not name an existing user with an email address.</returns>
    public static async Task<Shopper?> FindShopperAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        var email = user?.Email ?? user?.UserName;
        if (user?.UserName is null || email is null || !email.Contains('@'))
        {
            return null;
        }

        return new Shopper(user.UserName, email);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class ShopperResolver
{
    /// <summary>
    /// Finds the user named by the token. The stored user name is returned rather than the token's claim,
    /// whose casing is whatever was typed at sign-in and which must not select a different billing customer.
    /// </summary>
    /// <returns>Null when the token names no existing user.</returns>
    public static async Task<Shopper?> ResolveShopperAsync(this ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(name);
        return user?.UserName is null
            ? null
            : new Shopper(user.Id, user.UserName, user.Email ?? user.UserName);
    }
}

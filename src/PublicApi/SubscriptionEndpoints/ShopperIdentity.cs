using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class ShopperIdentity
{
    /// <summary>
    /// Maps the token's user name claim to the account it belongs to. The stored user name is used rather
    /// than the claim, which repeats whatever letter case was typed at sign-in.
    /// </summary>
    /// <returns>Null when the token names no existing account.</returns>
    public static async Task<Shopper?> FindShopperAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) return null;

        var user = await userManager.FindByNameAsync(name);
        return user?.UserName is null ? null : new Shopper(user.UserName, user.Email ?? user.UserName);
    }
}

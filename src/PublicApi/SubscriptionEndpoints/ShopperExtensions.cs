using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class ShopperExtensions
{
    /// <summary>
    /// Finds the user the token was issued to, or null when the account no longer exists. The token itself is
    /// not enough: it repeats the user name as typed at sign-in, so its casing varies for the same user.
    /// </summary>
    public static async Task<Shopper?> FindShopperAsync(this UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        var user = userName is null ? null : await userManager.FindByNameAsync(userName);

        return user?.UserName is null ? null : new Shopper(user.UserName, user.Email ?? user.UserName);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class UserManagerExtensions
{
    /// <summary>
    /// Resolves the shopper a token was issued to.
    /// </summary>
    /// <returns>Null when that account no longer exists.</returns>
    public static async Task<Subscriber?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(userName) ? null : await userManager.FindByNameAsync(userName);

        return user?.UserName == null ? null : new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}

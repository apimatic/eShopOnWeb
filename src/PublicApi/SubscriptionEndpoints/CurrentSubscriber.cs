using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the caller's token into the account that billing acts for. The identity never comes from
/// the request body or query.
/// </summary>
internal static class CurrentSubscriber
{
    /// <returns>Null when the token names no existing account.</returns>
    public static async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(name);

        return user?.UserName is null ? null : new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}

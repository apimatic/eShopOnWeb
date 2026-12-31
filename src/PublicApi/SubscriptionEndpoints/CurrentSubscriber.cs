using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class CurrentSubscriber
{
    /// <summary>
    /// The subscriber is always the user named in the token, never anything from the request. The user
    /// is read from the store so that the billing reference does not depend on how the name was typed
    /// at sign in. Null when the token names no existing user.
    /// </summary>
    public static async Task<Subscriber?> FindAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(userName)) return null;

        var user = await userManager.FindByNameAsync(userName);

        return user?.UserName is null ? null : Subscriber.ForUser(user.UserName, user.Email);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriberResolver
{
    /// <summary>
    /// The eShop user named by the caller's token, or null if there is no such user any more.
    /// Identity always comes from the token, never from the request.
    /// </summary>
    public static async Task<Subscriber?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName)) return null;

        var user = await userManager.FindByNameAsync(userName);
        if (user?.UserName is null) return null;

        return new Subscriber(user.UserName, string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email);
    }
}

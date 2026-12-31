using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberExtensions
{
    /// <summary>
    /// The shopper named by the token, or null if that account no longer exists. The identity is never
    /// taken from the request itself.
    /// </summary>
    public static async Task<Subscriber?> GetSubscriberAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await userManager.FindByNameAsync(name);

        return user?.UserName is null ? null : new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}

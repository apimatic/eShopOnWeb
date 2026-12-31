using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberExtensions
{
    /// <summary>
    /// Resolves the caller from the token's name claim. Going through the user store gives one canonical spelling
    /// of the user name, and rejects tokens that outlived their account.
    /// </summary>
    public static async Task<Subscriber?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await userManager.FindByNameAsync(name);
        return user?.UserName is null ? null : new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}

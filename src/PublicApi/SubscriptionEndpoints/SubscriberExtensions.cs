using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriberExtensions
{
    /// <summary>
    /// Resolves the caller from the token. The billing reference is the stored user name, not the
    /// claim, whose casing is whatever was typed at sign-in. (The user id is not used because it is
    /// regenerated on every restart with the in-memory database.)
    /// </summary>
    public static async Task<Subscriber?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) return null;

        var user = await userManager.FindByNameAsync(name);
        if (user?.UserName is null) return null;

        return new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}

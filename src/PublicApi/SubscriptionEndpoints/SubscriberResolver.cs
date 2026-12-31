using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>
    /// Maps the token's name claim to the stored account. The claim holds whatever casing was typed at
    /// sign-in, so the stored user name is used instead. Null when the account no longer exists.
    /// </summary>
    public static async Task<Subscriber?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) return null;

        var user = await userManager.FindByNameAsync(name);
        if (user?.UserName is null) return null;

        return new Subscriber(user.UserName, string.IsNullOrEmpty(user.Email) ? user.UserName : user.Email);
    }
}

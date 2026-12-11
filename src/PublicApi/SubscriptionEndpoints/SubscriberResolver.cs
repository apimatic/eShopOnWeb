using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>
    /// The JWT issued by this API carries only the user name (and roles), so the stable user id and email
    /// are resolved from Identity. The caller identity is never taken from the request body.
    /// </summary>
    public static async Task<SubscriberIdentity?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) return null;
        var user = await users.FindByNameAsync(name);
        if (user is null) return null;
        return new SubscriberIdentity(user.Id, user.UserName ?? name, user.Email ?? name);
    }
}

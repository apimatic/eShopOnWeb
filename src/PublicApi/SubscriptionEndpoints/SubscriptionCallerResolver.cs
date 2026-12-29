using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Resolves the caller from the JWT. Identity is never taken from a body, route or query.</summary>
public static class SubscriptionCallerResolver
{
    public static async Task<SubscriptionCaller> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.FindFirstValue(ClaimTypes.Name);
        var user = string.IsNullOrEmpty(userName) ? null : await userManager.FindByNameAsync(userName);
        if (user is null)
            throw new SubscriptionException(401, "Unknown user.");
        return new SubscriptionCaller(user.Id, user.UserName ?? userName!, user.Email);
    }
}

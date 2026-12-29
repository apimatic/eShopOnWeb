using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionCaller
{
    /// <summary>The caller's identity comes from the JWT only (never from a body, route or query).</summary>
    public static async Task<SubscriptionUser?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrEmpty(name)) return null;
        var user = await userManager.FindByNameAsync(name);
        if (user is null) return null;
        return new SubscriptionUser(user.Id, user.Email ?? user.UserName ?? name);
    }
}

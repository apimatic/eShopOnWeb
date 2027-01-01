using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class CallerResolver
{
    /// <summary>The caller's identity always comes from the JWT (ClaimTypes.Name), never from the request body.</summary>
    public static async Task<SubscriptionCaller?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrEmpty(name)) return null;
        var user = await users.FindByNameAsync(name);
        if (user is null) return null;
        return new SubscriptionCaller(name, user.Id, user.Email ?? name);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated eShopOnWeb user (from the JWT bearer token) into
/// the <see cref="EshopUser"/> identity used by the Maxio integration.
/// </summary>
internal static class SubscriptionUserResolver
{
    public static async Task<EshopUser?> ResolveAsync(ClaimsPrincipal? principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        return new EshopUser(user.Id, user.UserName ?? userName, user.Email);
    }
}
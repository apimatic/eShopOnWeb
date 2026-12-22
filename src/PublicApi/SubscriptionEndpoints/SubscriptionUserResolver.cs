using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the caller's eShopOnWeb user id from the JWT. The token service writes
/// ClaimTypes.Name = username (IdentityTokenClaimService); the subscription mapping store is keyed
/// by the Identity user id. A token without a usable identity fails closed with 401.
/// </summary>
internal static class SubscriptionUserResolver
{
    public static async Task<string> ResolveUserIdAsync(ClaimsPrincipal user, UserManager<ApplicationUser> userManager)
    {
        var userName = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrEmpty(userName))
        {
            throw new UserNotFoundException(string.Empty);
        }

        var applicationUser = await userManager.FindByNameAsync(userName);
        if (applicationUser is null)
        {
            throw new UserNotFoundException(userName);
        }

        return applicationUser.Id;
    }
}
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the authenticated eShopOnWeb user from the JWT bearer token.
/// The tokens issued by api/authenticate carry the user name in the standard
/// name claim; the identity user is then loaded so its stable id can be used
/// as the Maxio customer reference.
/// </summary>
internal static class SubscriptionUserResolver
{
    public static async Task<ApplicationUser?> ResolveAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager,
        CancellationToken cancellationToken = default)
    {
        var userName = principal.Identity?.Name
                       ?? principal.FindFirst(ClaimTypes.Name)?.Value
                       ?? principal.FindFirst("name")?.Value
                       ?? principal.FindFirst("unique_name")?.Value;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        return await userManager.FindByNameAsync(userName);
    }
}
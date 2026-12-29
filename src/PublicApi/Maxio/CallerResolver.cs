using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Resolves the authenticated eShop user from the JWT; the caller never supplies their own identity.</summary>
public static class CallerResolver
{
    public static async Task<SubscriptionCaller> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        // The token carries the username in ClaimTypes.Name (see IdentityTokenClaimService).
        var userName = principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name;
        var user = string.IsNullOrWhiteSpace(userName) ? null : await userManager.FindByNameAsync(userName);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(401, "Unknown user.");
        // The immutable user id is the Maxio customer reference (stable across username changes).
        return new SubscriptionCaller(user.Id, user.Email);
    }
}

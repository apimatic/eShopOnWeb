using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Derives the billing identity from the JWT-authenticated caller. The application's JWT
/// carries the user name (email); the persistent user id is resolved from the identity store.
/// </summary>
internal static class SubscriptionIdentity
{
    public static async Task<(string Key, string? Email)> ResolveAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        var name = principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new UnauthorizedAccessException("The request does not carry a user identity.");
        }

        var user = await userManager.FindByNameAsync(name).ConfigureAwait(false);
        return (user?.Id ?? name, user?.Email ?? name);
    }
}

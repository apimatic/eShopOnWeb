using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionUser
{
    /// <summary>Resolves the stable eShopOnWeb user id associated with the
    /// JWT caller. The token itself carries the user name, so we look the
    /// identity record up rather than trusting a client-supplied id.</summary>
    public static async Task<(string UserId, string Email)> ResolveAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name
            ?? principal.FindFirst(ClaimTypes.Name)?.Value;

        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("The request does not identify a user.");
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new UnauthorizedAccessException("The authenticated user was not found.");
        }

        return (user.Id, user.Email ?? user.UserName ?? userName);
    }
}

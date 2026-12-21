using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The JWT carries the user's email in ClaimTypes.Name; the stable user id comes from Identity.
/// </summary>
public static class SubscriptionUser
{
    public static async Task<(string Id, string Email)> ResolveAsync(
        ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new UnauthorizedAccessException();
        }

        var user = await userManager.FindByNameAsync(name).ConfigureAwait(false);
        if (user is null)
        {
            throw new UnauthorizedAccessException();
        }

        return (user.Id, string.IsNullOrWhiteSpace(user.Email) ? name : user.Email);
    }
}

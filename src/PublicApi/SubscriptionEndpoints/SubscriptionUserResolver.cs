using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Derives the Maxio customer reference for an eShopOnWeb user. Maxio requires the customer
/// reference to be unique per site, so a deterministic value derived from the user's stable
/// identity id makes customer creation idempotent: the same user always maps to the same
/// Maxio customer, across requests and across application restarts.
/// </summary>
internal static class SubscriptionCustomerReference
{
    public static string ForUser(string userId) => $"eshop-user-{userId}";
}

/// <summary>
/// Resolves the authenticated eShopOnWeb user (from the JWT bearer token) to the Identity
/// user account, so its id and email can be used for the Maxio customer.
/// </summary>
internal static class SubscriptionUserResolver
{
    public static async Task<ApplicationUser?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        return await userManager.FindByNameAsync(userName);
    }
}
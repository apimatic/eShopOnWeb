using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The JWT carries the username (email) rather than the Identity user id, so resolve
/// the id through UserManager before using it as the Maxio customer reference.
/// </summary>
public static class SubscriptionIdentity
{
    public static async Task<SubscriptionUser?> ResolveAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        var userName = principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        return user is null ? null : new SubscriptionUser(user.Id, user.Email ?? userName);
    }
}

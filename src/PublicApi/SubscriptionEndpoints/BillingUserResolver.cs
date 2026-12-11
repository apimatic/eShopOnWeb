using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingUserResolver
{
    /// <summary>
    /// Resolves the caller from the JWT (its name claim) to an eShop user. The billing reference is the
    /// normalised user name: it is stable across restarts, unlike the identity row id, which the
    /// in-memory store regenerates on every seed.
    /// </summary>
    public static async Task<BillingUser?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            return null;
        }

        var reference = user.UserName.Trim().ToLowerInvariant();
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName.Trim() : user.Email.Trim();
        return new BillingUser(reference, email);
    }
}

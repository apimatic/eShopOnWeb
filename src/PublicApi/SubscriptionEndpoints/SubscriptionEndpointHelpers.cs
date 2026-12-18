using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionEndpointHelpers
{
    public static async Task<SubscriptionUser?> ResolveUserAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        ApplicationUser? appUser = null;

        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            appUser = await userManager.FindByIdAsync(userId);
        }

        if (appUser is null)
        {
            var userName = principal.FindFirstValue(ClaimTypes.Name);
            if (!string.IsNullOrWhiteSpace(userName))
            {
                appUser = await userManager.FindByNameAsync(userName);
            }
        }

        if (appUser is null)
        {
            return null;
        }

        var email = appUser.Email ?? appUser.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var reference = (appUser.UserName ?? email).Trim().ToLowerInvariant();
        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShopOnWeb" : localPart;

        return new SubscriptionUser(reference, email, firstName, "Customer");
    }
}

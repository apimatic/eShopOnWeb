using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class AuthenticatedShopperResolver(UserManager<ApplicationUser> userManager)
{
    public async Task<ApplicationUser> ResolveAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            throw new SubscriptionBillingException(401, "Sign in to use subscriptions.");
        }

        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = string.IsNullOrWhiteSpace(userId)
            ? await userManager.FindByNameAsync(principal.Identity.Name ?? string.Empty)
            : await userManager.FindByIdAsync(userId);

        if (user is null)
        {
            throw new SubscriptionBillingException(401, "The signed-in account could not be found.");
        }

        return user;
    }
}

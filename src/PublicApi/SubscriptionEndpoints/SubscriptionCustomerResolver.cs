using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionCustomerResolver
{
    public static async Task<BillingCustomer?> ResolveAsync(HttpContext context, UserManager<ApplicationUser> userManager)
    {
        // The token issued by this API uses ClaimTypes.Name; accept the short JWT
        // "name" claim too so identity resolution works with other JWT issuers.
        var userName = context.User.FindFirst(ClaimTypes.Name)?.Value
            ?? context.User.FindFirst("name")?.Value
            ?? context.User.Identity?.Name;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var stableKey = (user.NormalizedUserName ?? user.UserName ?? userName).Trim().ToLowerInvariant();
        return new BillingCustomer(user.Id, user.Email ?? userName, user.UserName ?? userName, stableKey);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingEndpointIdentity
{
    public static async Task<BillingUserContext?> ResolveAsync(
        ClaimsPrincipal? principal,
        UserManager<ApplicationUser> userManager)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var userName = principal.Identity.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            userName = principal.FindFirst(ClaimTypes.Name)?.Value;
        }

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null || string.IsNullOrWhiteSpace(user.UserName))
        {
            return null;
        }

        return new BillingUserContext(
            user.Id,
            user.UserName,
            string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email);
    }
}

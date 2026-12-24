using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberIdentityResolver
{
    public static async Task<SubscriberIdentity?> ResolveAsync(
        ClaimsPrincipal? principal,
        UserManager<ApplicationUser> userManager)
    {
        var userName = principal?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        return SubscriberIdentity.Create(user.Id, user.Email, user.UserName);
    }
}
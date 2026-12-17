using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Models.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointIdentity
{
    public static async Task<ApplicationUser?> ResolveUserAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name
            ?? principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst(ClaimTypes.Email)?.Value
            ?? principal.FindFirst("unique_name")?.Value;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        return await userManager.FindByNameAsync(userName);
    }

    public static SubscriberIdentity ToSubscriber(ApplicationUser user)
    {
        var userName = user.UserName ?? user.Email ?? user.Id;
        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email;
        return new SubscriberIdentity(user.Id, userName, email);
    }
}

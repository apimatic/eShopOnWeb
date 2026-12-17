using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionUserResolver
{
    public static async Task<SubscriptionCustomer> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("The authenticated token does not contain a user name.");
        }

        var user = await userManager.FindByNameAsync(userName);
        var effectiveUserName = user?.UserName ?? userName;
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : effectiveUserName;
        var reference = $"eshop:{effectiveUserName.Trim().ToLowerInvariant()}";
        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;

        return new SubscriptionCustomer
        {
            Reference = reference,
            Email = email,
            FirstName = firstName,
            LastName = "Customer"
        };
    }
}

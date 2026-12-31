using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberExtensions
{
    /// <summary>
    /// Identifies the caller from their token. The user record only supplies the email address to bill.
    /// </summary>
    /// <returns>The subscriber, or null if the token does not name a user.</returns>
    public static async Task<Subscriber?> ToSubscriberAsync(this ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        return new Subscriber(userName, user?.Email);
    }
}

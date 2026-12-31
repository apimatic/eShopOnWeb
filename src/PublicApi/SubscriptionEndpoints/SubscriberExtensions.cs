using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberExtensions
{
    /// <summary>
    /// Works out who to bill from the caller's token. The token only carries the user name; the email
    /// address comes from the account, falling back to the user name, which registration sets to the
    /// email address.
    /// </summary>
    public static async Task<Subscriber> GetSubscriberAsync(this UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new BadHttpRequestException("The access token does not identify a user", StatusCodes.Status401Unauthorized);
        }

        var account = await userManager.FindByNameAsync(userName);
        var email = string.IsNullOrWhiteSpace(account?.Email) ? userName : account.Email;

        return new Subscriber(userName, email);
    }
}

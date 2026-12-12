using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>
    /// Builds the <see cref="Subscriber"/> for the token's user. The user name (the token's name claim) is the
    /// stable identity; the e-mail comes from the Identity store, falling back to the user name (eShopOnWeb
    /// user names are e-mail addresses). Returns null when the token carries no user name.
    /// </summary>
    public static async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        var email = string.IsNullOrWhiteSpace(user?.Email) ? userName : user.Email;
        return new Subscriber(userName, email);
    }
}

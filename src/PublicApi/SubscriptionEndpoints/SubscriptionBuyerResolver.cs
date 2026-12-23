using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionBuyerResolver
{
    /// <summary>
    /// Resolves the caller of an authenticated request to the eShopOnWeb user it belongs to.
    /// The identity comes solely from the validated token; the user record supplies the canonical
    /// user name (the buyer id used across baskets and orders) and email. Returns null when the
    /// token does not correspond to an existing user.
    /// </summary>
    public static async Task<SubscriptionBuyer?> ResolveAsync(ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager,
        string? firstName = null,
        string? lastName = null)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (string.IsNullOrWhiteSpace(user?.UserName))
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        return new SubscriptionBuyer(user.UserName, email, firstName, lastName);
    }
}

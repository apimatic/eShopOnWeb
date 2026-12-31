using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriberExtensions
{
    /// <summary>
    /// Finds the user a token was issued to. Returns null if the account no longer exists: tokens outlive the
    /// accounts they were issued to, and must not be able to incur charges for them.
    /// </summary>
    public static async Task<Subscriber?> FindSubscriberAsync(this UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(userName) ? null : await userManager.FindByNameAsync(userName);

        return user?.UserName is null ? null : new Subscriber(user.UserName, user.Email ?? user.UserName);
    }
}

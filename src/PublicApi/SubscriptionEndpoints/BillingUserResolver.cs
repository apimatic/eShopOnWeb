using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingUserResolver
{
    /// <summary>
    /// The shopper named by the bearer token, or null when that account no longer exists. The token holds
    /// the name as typed at sign-in, so the stored user name is used instead.
    /// </summary>
    public static async Task<BillingUser?> GetBillingUserAsync(this HttpContext context)
    {
        var name = context.User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var userManager = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByNameAsync(name);

        return user?.UserName is null ? null : new BillingUser(user.UserName, user.Email ?? user.UserName);
    }
}

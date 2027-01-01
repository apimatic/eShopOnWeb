using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>The caller is whoever the JWT says; the token carries the user name, the immutable id comes from Identity.</summary>
    public static async Task<Subscriber> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await userManager.FindByNameAsync(name);
        if (user is null)
        {
            throw new SubscriptionException(401, "The caller could not be identified.");
        }
        return new Subscriber(user.Id, user.Email ?? user.UserName ?? name!, user.UserName ?? name!);
    }
}

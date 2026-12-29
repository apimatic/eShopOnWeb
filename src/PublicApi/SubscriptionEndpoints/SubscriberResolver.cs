using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Resolves the caller from the JWT (the token carries only the username) to the stable Identity user.</summary>
public static class SubscriberResolver
{
    public static async Task<Subscriber> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await users.FindByNameAsync(name);
        if (user is null)
            throw new SubscriptionException(401, "The authenticated user could not be found.");
        return new Subscriber(user.Id, user.Email ?? string.Empty);
    }
}

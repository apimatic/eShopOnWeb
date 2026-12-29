using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Resolves the caller from the JWT (ClaimTypes.Name). The Maxio customer reference is the Identity user's stable id.</summary>
public static class SubscriberResolver
{
    public static async Task<Subscriber> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        var user = string.IsNullOrEmpty(name) ? null : await users.FindByNameAsync(name);
        if (user is null)
            throw new SubscriptionException(401, "The caller is not a known user.");
        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
            throw new SubscriptionException(422, "The user has no email address.");
        return new Subscriber(user.Id, email);
    }
}

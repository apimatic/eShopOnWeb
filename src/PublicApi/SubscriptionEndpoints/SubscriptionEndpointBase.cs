using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Resolves the caller from the JWT (it carries only the user name) to the stable user id.</summary>
public static class CallerResolver
{
    public static async Task<SubscriberIdentity?> ResolveAsync(System.Security.Claims.ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, CancellationToken ct)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await users.FindByNameAsync(name);
        return user is null ? null : new SubscriberIdentity(user.Id, user.Email ?? string.Empty);
    }
}

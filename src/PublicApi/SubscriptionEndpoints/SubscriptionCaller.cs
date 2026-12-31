using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The signed-in shopper making the request, and the token that ends when they disconnect.</summary>
public record SubscriptionCaller(Subscriber Subscriber, CancellationToken RequestAborted)
{
    /// <summary>Identity comes only from the bearer token, never from the request.</summary>
    /// <returns>Null when the token names no user of this store.</returns>
    public static async Task<SubscriptionCaller?> FromAsync(ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager, CancellationToken requestAborted)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(name);
        if (user?.UserName is null)
        {
            return null;
        }

        return new SubscriptionCaller(new Subscriber(user.UserName, user.Email ?? user.UserName), requestAborted);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the identity in the bearer token into the subscriber known to billing.
/// </summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    /// <returns>Null when the token does not identify an existing user.</returns>
    public async Task<Subscriber?> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) return null;

        var user = await _userManager.FindByNameAsync(name);
        if (user?.UserName is null) return null;

        // The stored user name, not the token's (which keeps whatever casing was typed at sign in).
        // The user name is used rather than the Identity id because the id is regenerated on every start
        // with the in-memory database, which would orphan the billing customer.
        var reference = user.UserName.ToLowerInvariant();
        var email = user.Email ?? user.UserName;

        // eShopOnWeb keeps no personal names, and Maxio requires both.
        return new Subscriber(reference, email, email.Split('@')[0], "eShopOnWeb");
    }
}

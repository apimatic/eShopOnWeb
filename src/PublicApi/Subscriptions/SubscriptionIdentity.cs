using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionUser(string UserKey, string Email);

/// <summary>
/// Derives the billing user key from the JWT's identity, not from request input.
/// The token minted by this app carries ClaimTypes.Name (the username/email);
/// NameIdentifier/sub are accepted for tokens minted elsewhere.
/// </summary>
public static class SubscriptionIdentity
{
    public static async Task<SubscriptionUser?> ResolveAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        if (principal.Identity?.IsAuthenticated != true) return null;

        var claim = principal.FindFirst(ClaimTypes.NameIdentifier)
                    ?? principal.FindFirst("sub")
                    ?? principal.FindFirst("unique_name")
                    ?? principal.FindFirst(ClaimTypes.Name);

        if (claim is null || string.IsNullOrWhiteSpace(claim.Value)) return null;

        var namedUser = await userManager.FindByNameAsync(claim.Value);
        if (namedUser is not null)
        {
            return new SubscriptionUser(namedUser.Id, namedUser.Email ?? claim.Value);
        }

        return new SubscriptionUser(claim.Value, claim.Value);
    }
}

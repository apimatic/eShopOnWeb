using System;
using System.Security.Claims;
using Microsoft.eShopWeb.Infrastructure.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns the caller's JWT claims into a stable identity for Maxio references. The token
/// issued by this API carries ClaimTypes.NameIdentifier (the Identity user id) and the
/// user name; the NameIdentifier claim is preferred because it never changes.
/// </summary>
public static class SubscriptionIdentityResolver
{
    public static SubscriptionIdentity Resolve(ClaimsPrincipal user)
    {
        var userId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                     ?? user.FindFirst("sub")?.Value;
        var name = user.FindFirst(ClaimTypes.Name)?.Value
                   ?? user.FindFirst("preferred_username")?.Value
                   ?? user.Identity?.Name;
        var email = user.FindFirst(ClaimTypes.Email)?.Value
                    ?? (name?.Contains('@') == true ? name : string.Empty);

        if (string.IsNullOrWhiteSpace(userId) && string.IsNullOrWhiteSpace(name))
        {
            throw new UnauthorizedAccessException("The token does not identify a shopper.");
        }

        var userKey = string.IsNullOrWhiteSpace(userId) ? $"username:{name}" : userId;
        return new SubscriptionIdentity(userKey, email, name ?? email);
    }
}
